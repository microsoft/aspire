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

    [Fact]
    public void ReadsPythonFixtureAndReproducesItsCanonicalEnvelope()
    {
        var fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json"));
        using var compressed = Compress(fixture);
        var envelope = SeedCodec.Read(compressed, "microsoft/aspire", s_now);
        var record = envelope["state"]!["records"]![0]!;
        Assert.Equal(9007199254740993L, record["id"]!.GetValue<long>());
        var config = SeedConfig.Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", "producer-config.json"));
        Assert.True(JsonNode.DeepEquals(config.Identity(), envelope["identity"]));
        Assert.True(JsonNode.DeepEquals(envelope["state"]!["identity"]!["lanes"],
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
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json"));
        using var changed = Compress(Encoding.UTF8.GetBytes(fixture.Replace("9007199254740993", "9007199254740994", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => SeedCodec.Read(changed, "microsoft/aspire", s_now));
        using var compressed = Compress(Encoding.UTF8.GetBytes(fixture));
        using var truncated = new MemoryStream(compressed.ToArray()[..^1]);
        Assert.Throws<EndOfStreamException>(() => SeedCodec.Read(truncated, "microsoft/aspire", s_now));
    }

    [Fact]
    public void RefusesToPublishFieldsOutsideRecordAllowlist()
    {
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json"));
        var envelope = JsonNode.Parse(fixture)!.AsObject();
        envelope["state"]!["records"]![0]!["url"] = "https://example.com/private";
        using var result = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => SeedCodec.Write(result, "microsoft/aspire", s_now, envelope));
        Assert.Equal(0, result.Length);
    }

    private static MemoryStream Compress(byte[] bytes)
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
