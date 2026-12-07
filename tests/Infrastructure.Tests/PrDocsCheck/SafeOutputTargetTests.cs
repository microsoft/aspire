// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.PrDocsCheck;
using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Tests for the pr-docs-check <c>resolve-safe-output-target</c> command, which resolves the
/// aspire.dev branch a <c>create_pull_request</c> safe output targets.
/// </summary>
public sealed class SafeOutputTargetTests(ITestOutputHelper output)
{
    private const long ExpectedSourcePrNumber = 17235;
    private const string RawBaseCommit = "aa2777825624f037a77160728939e36f7c788eff";

    [Fact]
    public void NotificationBeforeTerminalCreationPasses()
    {
        Assert.Equal(
            "release/13.5",
            SafeOutputTarget.Resolve(
                new JsonObject { ["items"] = new JsonArray(Notification(), CreateItem(("base", "release/13.5"))) },
                ExpectedSourcePrNumber,
                [Notification(), RawCreateItem()]));
    }

    [Fact]
    public void CurrentBasePasses()
    {
        Assert.Equal(
            "release/13.5",
            SafeOutputTarget.Resolve(Payload([CreateItem(("base", "release/13.5"))]), ExpectedSourcePrNumber));
    }

    [Fact]
    public void LegacyBaseBranchPasses()
    {
        Assert.Equal(
            "release/13.5",
            SafeOutputTarget.Resolve(Payload([CreateItem(("base_branch", "release/13.5"))]), ExpectedSourcePrNumber));
    }

    [Fact]
    public void RecoveryIncidentUsesRawServerMetadata()
    {
        // Captured from workflow run 32112079288, where gh-aw canonicalization dropped the
        // create_pull_request base and only the raw JSONL kept it.
        var canonicalPayload = SafeOutputTarget.LoadPayload(TestDataPath("run-32112079288-agent_output.json"));
        var rawSafeOutputs = SafeOutputTarget.LoadRawSafeOutputs(TestDataPath("run-32112079288-safeoutputs.jsonl"));

        Assert.Equal("release/13.5", SafeOutputTarget.Resolve(canonicalPayload, ExpectedSourcePrNumber, rawSafeOutputs));
    }

    [Fact]
    public void AgreeingCanonicalRawAndNotificationPass()
    {
        Assert.Equal(
            "release/13.5",
            SafeOutputTarget.Resolve(
                Payload([CreateItem(("base", "release/13.5"), ("base_branch", "release/13.5"))]),
                ExpectedSourcePrNumber,
                [RawCreateItem()]));
    }

    [Fact]
    public void ConflictingCreateFieldsFail()
    {
        var error = Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem(("base", "release/13.5"), ("base_branch", "main"))]),
            ExpectedSourcePrNumber));

        Assert.Equal("Canonical create_pull_request base and base_branch disagree.", error.Message);
    }

    [Fact]
    public void CreateAndNotificationConflictFails()
    {
        var error = Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem(("base", "main"))], [Notification(targetBranch: "release/13.5")]),
            ExpectedSourcePrNumber));

        Assert.Equal(
            "Canonical create_pull_request target branch main does not match notify_source_pr target_branch release/13.5.",
            error.Message);
    }

    [Fact]
    public void CanonicalAndRawConflictFails()
    {
        var error = Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem(("base", "main"))], [Notification(targetBranch: "main")]),
            ExpectedSourcePrNumber,
            [RawCreateItem()]));

        Assert.Equal(
            "Canonical create_pull_request target branch main does not match raw create_pull_request target branch release/13.5.",
            error.Message);
    }

    [Fact]
    public void RawAndNotificationConflictFails()
    {
        var error = Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem()], [Notification(targetBranch: "main")]),
            ExpectedSourcePrNumber,
            [RawCreateItem()]));

        Assert.Equal(
            "Raw create_pull_request target branch release/13.5 does not match notify_source_pr target_branch main.",
            error.Message);
    }

    [Fact]
    public void MissingRawMetadataFailsWhenCanonicalBaseIsAbsent()
    {
        var error = Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem()]),
            ExpectedSourcePrNumber));

        Assert.Equal(
            "Canonical create_pull_request target branch is missing and raw safe-output metadata is unavailable.",
            error.Message);
    }

    public static TheoryData<string> MalformedRawMetadata => new()
    {
        $$"""{"type":"create_pull_request","base_commit":"{{RawBaseCommit}}"}""",
        RawCreateItem(("base", "release/latest")).ToJsonString(),
        RawCreateItem(("base_branch", 13.5)).ToJsonString(),
        RawCreateItem(("base", "main")).ToJsonString(),
        WithoutField(RawCreateItem(), "base_commit").ToJsonString(),
        RawCreateItem(("base_commit", "not-a-commit")).ToJsonString(),
    };

    [Theory]
    [MemberData(nameof(MalformedRawMetadata))]
    public void MalformedRawMetadataFails(string rawCreate)
    {
        Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem()]),
            ExpectedSourcePrNumber,
            [JsonNode.Parse(rawCreate)]));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    public void MissingAndDuplicateRawCreateItemsFail(string name)
    {
        JsonNode?[] rawSafeOutputs = name == "missing" ? [Notification()] : [RawCreateItem(), RawCreateItem()];

        Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem()]),
            ExpectedSourcePrNumber,
            rawSafeOutputs));
    }

    public static TheoryData<string> MalformedCreateItems => new()
    {
        CreateItem(("base", 13.5)).ToJsonString(),
        CreateItem(("base", "release/latest")).ToJsonString(),
        CreateItem(("base_branch", 13.5)).ToJsonString(),
        CreateItem(("base_branch", "release/latest")).ToJsonString(),
    };

    [Theory]
    [MemberData(nameof(MalformedCreateItems))]
    public void MalformedCreateTargetsFail(string create)
    {
        Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([JsonNode.Parse(create)!.AsObject()]),
            ExpectedSourcePrNumber));
    }

    public static TheoryData<string> MalformedNotifications => new()
    {
        Notification(targetBranch: 13.5).ToJsonString(),
        Notification(targetBranch: "release/latest").ToJsonString(),
        Notification(result: 1).ToJsonString(),
        Notification(result: "skipped").ToJsonString(),
        // A JSON float literal must not satisfy the integer PR number contract.
        Notification(sourcePrNumber: JsonNode.Parse("17235.0")).ToJsonString(),
        Notification(sourcePrNumber: 17236).ToJsonString(),
        WithoutField(Notification(), "result").ToJsonString(),
        WithoutField(Notification(), "source_pr_number").ToJsonString(),
        WithoutField(Notification(), "target_branch").ToJsonString(),
    };

    [Theory]
    [MemberData(nameof(MalformedNotifications))]
    public void MalformedNotificationsFail(string notify)
    {
        Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(
            Payload([CreateItem()], [JsonNode.Parse(notify)!.AsObject()]),
            ExpectedSourcePrNumber));
    }

    [Theory]
    [InlineData("missing create")]
    [InlineData("duplicate create")]
    [InlineData("missing notification")]
    [InlineData("duplicate notification")]
    public void MissingAndDuplicateItemsFail(string name)
    {
        var payload = name switch
        {
            "missing create" => Payload([]),
            "duplicate create" => Payload([CreateItem(), CreateItem()]),
            "missing notification" => Payload([CreateItem()], []),
            "duplicate notification" => Payload([CreateItem()], [Notification(), Notification()]),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

        Assert.Throws<SafeOutputTargetException>(() => SafeOutputTarget.Resolve(payload, ExpectedSourcePrNumber));
    }

    [Fact]
    public void CliWritesResolvedBranch()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var agentOutput = Path.Combine(workspace.Path, "agent_output.json");
        var rawSafeOutputs = Path.Combine(workspace.Path, "safeoutputs.jsonl");
        var githubOutput = Path.Combine(workspace.Path, "github_output.txt");
        File.WriteAllText(agentOutput, Payload([CreateItem()]).ToJsonString());
        File.WriteAllText(rawSafeOutputs, RawCreateItem().ToJsonString() + "\n");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exitCode = new Cli(stdout, stderr, _ => null, workspace.Path).RunResolveSafeOutputTarget(
        [
            "--agent-output", agentOutput,
            "--raw-safe-outputs", rawSafeOutputs,
            "--github-output", githubOutput,
            "--expected-source-pr-number", ExpectedSourcePrNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("branch=release/13.5\n", File.ReadAllText(githubOutput));
    }

    private static string TestDataPath(string name) => Path.Combine(AppContext.BaseDirectory, "PrDocsCheck", "TestData", name);

    private static JsonObject CreateItem(params (string Name, JsonNode? Value)[] targetFields)
    {
        var item = new JsonObject
        {
            ["type"] = "create_pull_request",
            ["title"] = "Draft docs",
            ["body"] = "Docs",
        };
        foreach (var (name, value) in targetFields)
        {
            item[name] = value;
        }

        return item;
    }

    private static JsonObject Notification(JsonNode? result = null, JsonNode? sourcePrNumber = null, JsonNode? targetBranch = null) => new()
    {
        ["type"] = "notify_source_pr",
        ["result"] = result ?? "drafted",
        ["source_pr_number"] = sourcePrNumber ?? ExpectedSourcePrNumber,
        ["target_branch"] = targetBranch ?? "release/13.5",
    };

    private static JsonObject RawCreateItem(params (string Name, JsonNode? Value)[] targetFields)
    {
        var item = new JsonObject
        {
            ["type"] = "create_pull_request",
            ["title"] = "Draft docs",
            ["body"] = "Docs",
            ["base_branch"] = "release/13.5",
            ["base_commit"] = RawBaseCommit,
        };
        foreach (var (name, value) in targetFields)
        {
            item[name] = value;
        }

        return item;
    }

    private static JsonObject WithoutField(JsonObject item, string name)
    {
        item.Remove(name);
        return item;
    }

    private static JsonObject Payload(JsonObject[] create, JsonObject[]? notifications = null)
        => new() { ["items"] = new JsonArray([.. create, .. notifications ?? [Notification()]]) };
}
