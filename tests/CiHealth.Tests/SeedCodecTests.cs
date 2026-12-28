// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace CiHealth.Tests;

public class SeedCodecTests
{
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");

    [Theory]
    [InlineData("github-seed-v3.json")]
    [InlineData("mixed-seed-v3.json")]
    public void RoundTripsCanonicalV3Fixture(string name)
    {
        var fixture = File.ReadAllBytes(Fixture(name));
        using var compressed = Compress(fixture);
        var envelope = SeedCodec.Read(compressed, "microsoft/aspire", s_now);
        var record = envelope["state"]!["records"]![0]!;
        Assert.Equal(9007199254740993L, record["id"]!.GetValue<long>());
        Assert.Equal("github:microsoft/aspire:9007199254740993", record["identity"]!.GetValue<string>());
        var config = SeedConfig.Read(Fixture("producer-config.json"));
        Assert.True(JsonNode.DeepEquals(config.Identity(), envelope["identity"]));
        var githubLanes = envelope["state"]!["identity"]!["lanes"]!.AsArray()
            .Where(node => node!["provider"]!.GetValue<string>() == "github-actions");
        Assert.True(JsonNode.DeepEquals(new JsonArray(githubLanes.Select(node => node!.DeepClone()).ToArray()),
            new JsonArray(config.Sources.SelectMany(source => source.Branches
                .Where(branch => branch != SeedConfig.ReleaseSelector).Select(source.ForBranch))
                .Select(lane => lane.ToIdentity()).ToArray())));

        using var result = new MemoryStream();
        SeedCodec.Write(result, "microsoft/aspire", s_now, envelope);
        result.Position = 0;
        using var gzip = new GZipStream(result, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        Assert.Equal(Encoding.UTF8.GetString(fixture), reader.ReadToEnd());
    }

    [Fact]
    public void RejectsChecksumMismatchAndTruncatedGzip()
    {
        var fixture = File.ReadAllText(Fixture("github-seed-v3.json"));
        using var changed = Compress(Encoding.UTF8.GetBytes(fixture.Replace("9007199254740993", "9007199254740994", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => SeedCodec.Read(changed, "microsoft/aspire", s_now));
        using var compressed = Compress(Encoding.UTF8.GetBytes(fixture));
        using var truncated = new MemoryStream(compressed.ToArray()[..^1]);
        Assert.Throws<EndOfStreamException>(() => SeedCodec.Read(truncated, "microsoft/aspire", s_now));
    }

    [Fact]
    public void RejectsChecksumValidNonCanonicalJson()
    {
        var fixture = File.ReadAllText(Fixture("github-seed-v3.json"));
        using var compressed = Compress(Encoding.UTF8.GetBytes(" " + fixture));
        var error = Assert.Throws<InvalidDataException>(() => SeedCodec.Read(compressed, "microsoft/aspire", s_now));
        Assert.Contains("canonical JSON", error.Message);
    }

    [Theory]
    [InlineData("github-actions", "private_url", "https://example.com/private", "non-allowlisted fields")]
    [InlineData("github-actions", "url", "https://github.com/microsoft/aspire/actions/runs/9007199254740993?token=x", "GitHub run URL")]
    [InlineData("github-actions", "raw_reason", "pull_request", "GitHub run URL or raw outcome")]
    [InlineData("azure-devops", "source_id", "azure:example-org/example-project/99", "run identity")]
    [InlineData("azure-devops", "url", "https://dev.azure.com/example-org/example-project/_build/results?buildId=125", "Azure build URL")]
    [InlineData("azure-devops", "raw_status", "notStarted", "Azure build outcome")]
    [InlineData("azure-devops", "raw_result", "canceled", "Azure build outcome")]
    [InlineData("azure-devops", "raw_reason", "manual", "trigger reason")]
    public void RejectsUntrustedFieldsAndInconsistentRunMetadata(string provider, string field, string value, string message)
    {
        var envelope = ReadMixedFixture();
        var record = envelope["state"]!["records"]!.AsArray().First(node => node!["source"]!.GetValue<string>() == provider)!;
        record[field] = value;
        AssertRefusesToWrite(envelope, message);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("wrong-attempt")]
    [InlineData("duplicate-scope")]
    [InlineData("invalid-guid")]
    public void RejectsMislinkedOrInvalidAzureRetryEvidence(string variant)
    {
        var envelope = ReadMixedFixture();
        var attempts = envelope["state"]!["evidence"]!["attempts"]!.AsObject();
        const string key = "azure:example-org/example-project/42:123:1";
        var evidence = attempts[key]!.AsObject();
        switch (variant)
        {
            case "queued":
                attempts.Remove(key);
                attempts["azure:example-org/example-project/42:124:1"] = evidence;
                break;
            case "wrong-attempt":
                attempts.Remove(key);
                attempts["azure:example-org/example-project/42:123:2"] = evidence;
                break;
            case "duplicate-scope":
                evidence["retry_scopes"]!.AsArray().Add(evidence["retry_scopes"]![0]!.DeepClone());
                break;
            case "invalid-guid":
                evidence["retry_scopes"]![0]!["record_id"] = "not-a-guid";
                break;
        }
        AssertRefusesToWrite(envelope, variant is "queued" or "wrong-attempt" ? "eligible run attempt" : "Azure retry scope");
    }

    [Fact]
    public void AllowsRetryEvidenceForACompletedUncountedBuildWithNoInitialAttempt()
    {
        var envelope = ReadMixedFixture();
        var state = envelope["state"]!;
        var canceled = state["records"]!.AsArray().Single(node => node!["raw_result"]?.GetValue<string>() == "canceled")!;
        var attempts = state["evidence"]!["attempts"]!.AsObject();
        var evidence = attempts["azure:example-org/example-project/42:123:1"]!.DeepClone();
        foreach (var field in new[] { "identity", "lane_id", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at" })
        {
            evidence[field] = canceled[field]?.DeepClone();
        }
        evidence["run_id"] = canceled["id"]!.DeepClone();
        const string key = "azure:example-org/example-project/42:125:1";
        attempts[key] = evidence;
        using var result = new MemoryStream();
        SeedCodec.Write(result, "microsoft/aspire", s_now, envelope);
        result.Position = 0;
        var read = SeedCodec.Read(result, "microsoft/aspire", s_now);
        Assert.True(JsonNode.DeepEquals(evidence, read["state"]!["evidence"]!["attempts"]![key]));
    }

    [Fact]
    public void ADateCoveredByAnotherLaneDoesNotCoverAnAzureBuild()
    {
        var envelope = ReadMixedFixture();
        var coverage = envelope["state"]!["coverage"]!;
        const string day = "2026-12-14";
        Assert.NotNull(coverage["github-ci-main"]!["date_observed_at"]![day]);
        Assert.True(coverage["azure-ci-main"]!["date_observed_at"]!.AsObject().Remove(day));
        AssertRefusesToWrite(envelope, "lane's populated dates");
    }

    [Fact]
    public void TheSameNumericIdCanBelongToDifferentSources()
    {
        var envelope = ReadMixedFixture();
        var state = envelope["state"]!;
        var pr = Assert.Single(state["pr_ci_records"]!.AsArray())!;
        var id = pr["id"]!.GetValue<long>();
        var canceled = state["records"]!.AsArray().Single(node => node!["raw_result"]?.GetValue<string>() == "canceled")!;
        canceled["id"] = id;
        canceled["identity"] = FormattableString.Invariant($"azure:example-org/example-project/42:{id}");
        canceled["url"] = FormattableString.Invariant($"https://dev.azure.com/example-org/example-project/_build/results?buildId={id}");

        using var output = new MemoryStream();
        SeedCodec.Write(output, "microsoft/aspire", s_now, envelope);
        output.Position = 0;
        var decoded = SeedCodec.Read(output, "microsoft/aspire", s_now)["state"]!;
        Assert.Equal(id, Assert.Single(decoded["pr_ci_records"]!.AsArray())!["id"]!.GetValue<long>());
        Assert.Equal(canceled["identity"]!.GetValue<string>(), decoded["records"]!.AsArray()
            .Single(row => row!["id"]!.GetValue<long>() == id)!["identity"]!.GetValue<string>());
    }

    [Fact]
    public void AzureBuildScopeAndLinkUseTheEscapedProjectSlug()
    {
        var fixture = File.ReadAllText(Fixture("mixed-seed-v3.json")).Replace(
            "/example-project/", "/example%20project/", StringComparison.Ordinal).Replace(
            "\"project\":\"example-project\"", "\"project\":\"Example Project\"", StringComparison.Ordinal);
        var envelope = JsonNode.Parse(fixture)!.AsObject();
        using var result = new MemoryStream();
        SeedCodec.Write(result, "microsoft/aspire", s_now, envelope);
        result.Position = 0;
        var read = SeedCodec.Read(result, "microsoft/aspire", s_now);
        var record = read["state"]!["records"]!.AsArray().First(node => node!["source"]!.GetValue<string>() == "azure-devops")!;
        Assert.Equal("azure:example-org/example%20project/42:123", record["identity"]!.GetValue<string>());
        Assert.Equal("https://dev.azure.com/example-org/example%20project/_build/results?buildId=123", record["url"]!.GetValue<string>());
    }

    private static void AssertRefusesToWrite(JsonObject envelope, string message)
    {
        using var result = new MemoryStream();
        var error = Assert.Throws<InvalidDataException>(() => SeedCodec.Write(result, "microsoft/aspire", s_now, envelope));
        Assert.Contains(message, error.Message);
        Assert.Equal(0, result.Length);
    }

    private static JsonObject ReadMixedFixture() => JsonNode.Parse(File.ReadAllBytes(Fixture("mixed-seed-v3.json")))!.AsObject();

    internal static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    internal static MemoryStream Compress(byte[] bytes)
    {
        var result = new MemoryStream();
        using (var gzip = new GZipStream(result, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(bytes);
        }
        result.Position = 0;
        return result;
    }
}
