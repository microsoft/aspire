// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for .github/workflows/pr-skills-check.md: the deterministic gate and outcome helpers in
/// pr-skills-check/pr-skills-check.cjs.
/// </summary>
[Trait("Category", "AgenticWorkflow")]
public sealed class PrSkillsCheckWorkflowTests : IDisposable
{
    private const string Marker42 = "<!-- pr-skills-check:source=microsoft/aspire#42 -->";

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;
    private readonly string _harnessPath;
    private readonly string _helperPath;

    public PrSkillsCheckWorkflowTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _harnessPath = Path.Combine(RepoRoot.Path, "tests", "Infrastructure.Tests", "WorkflowScripts", "pr-skills-check.harness.js");
        File.WriteAllText(Path.Combine(_workspace.Path, "package.json"), """{"type":"module"}""");
        _helperPath = Path.Combine(_workspace.Path, "pr-skills-check.cjs");
        File.Copy(Path.Combine(RepoRoot.Path, ".github", "workflows", "pr-skills-check", "pr-skills-check.cjs"), _helperPath);
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["node"])]
    public async Task FindExistingProposalsIncludesClosedAndMergedProposalsForTheSourcePrOnly()
    {
        var result = await InvokeHarnessAsync<JsonArray>(
            "findExistingProposals",
            new
            {
                sourcePr = 42,
                pulls = new object[]
                {
                    new { number = 9, html_url = "https://github.com/microsoft/aspire-skills/pull/9", state = "closed", merged_at = "2026-12-01T00:00:00Z", body = $"x\n{Marker42}" },
                    new { number = 7, html_url = "https://github.com/microsoft/aspire-skills/pull/7", state = "closed", merged_at = (string?)null, body = Marker42 },
                    new { number = 8, html_url = "https://github.com/microsoft/aspire-skills/pull/8", state = "open", merged_at = (string?)null, body = "<!-- pr-skills-check:source=microsoft/aspire#421 -->" },
                    new { number = 10, html_url = "https://github.com/microsoft/aspire-skills/pull/10", state = "open", merged_at = (string?)null, body = (string?)null },
                }
            });

        Assert.Equal(
            """[{"number":7,"url":"https://github.com/microsoft/aspire-skills/pull/7","state":"closed"},{"number":9,"url":"https://github.com/microsoft/aspire-skills/pull/9","state":"merged"}]""",
            result.ToJsonString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GateAcceptsOneDraftedProposalWithTheSourceMarker()
    {
        var result = await ValidateAsync(AgentOutput(CreateItem(Marker42), Notification("drafted")), pulls: []);

        Assert.Equal(new GateResult(true, null), result);
    }

    public static TheoryData<string, string> RejectedCreateRequests => new()
    {
        { "duplicate-closed", "already exists: https://github.com/microsoft/aspire-skills/pull/5 (closed)" },
        { "wrong-marker", "exactly one provenance marker for microsoft/aspire#42" },
        { "two-markers", "exactly one provenance marker for microsoft/aspire#42" },
        { "wrong-base", "create_pull_request base must be dev" },
        { "missing-notification", "Expected exactly one notify_source_pr item, found 0." },
        { "not-drafted", "result must be drafted" },
        { "other-source", "does not match source PR 42" },
        { "two-creates", "Expected exactly one create_pull_request item, found 2." },
    };

    [Theory]
    [MemberData(nameof(RejectedCreateRequests))]
    [RequiresTools(["node"])]
    public async Task GateRejectsUnsafeCreateRequests(string scenario, string expectedError)
    {
        object[] pulls = scenario == "duplicate-closed"
            ? [new { number = 5, html_url = "https://github.com/microsoft/aspire-skills/pull/5", state = "closed", body = Marker42 }]
            : [];
        object[] items = scenario switch
        {
            "duplicate-closed" => [CreateItem(Marker42), Notification("drafted")],
            "wrong-marker" => [CreateItem("<!-- pr-skills-check:source=microsoft/aspire#43 -->"), Notification("drafted")],
            "two-markers" => [CreateItem($"{Marker42}\n<!-- pr-skills-check:source=microsoft/aspire#43 -->"), Notification("drafted")],
            "wrong-base" => [CreateItem(Marker42, baseBranch: "main"), Notification("drafted")],
            "missing-notification" => [CreateItem(Marker42)],
            "not-drafted" => [CreateItem(Marker42), Notification("no_impact")],
            "other-source" => [CreateItem(Marker42), Notification("drafted", sourcePr: 43)],
            "two-creates" => [CreateItem(Marker42), CreateItem(Marker42), Notification("drafted")],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        var result = await ValidateAsync(new { items }, pulls);

        Assert.False(result.Ok);
        Assert.Contains(expectedError, result.Error);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task OutcomeLinksAVerifiedDraftProposal()
    {
        var outcome = await EvaluateAsync(
            AgentOutput(Notification("drafted", summary: "Updates the terminal skill.")),
            "https://github.com/microsoft/aspire-skills/pull/12",
            new { number = 12, draft = true, @base = new { @ref = "dev" }, body = Marker42 });

        Assert.Equal("drafted", outcome.RenderKind);
        Assert.False(outcome.Failed);
        Assert.Equal(
            """
            <!-- pr-skills-check:notify-source-pr -->
            Skills update proposed in [microsoft/aspire-skills#12](https://github.com/microsoft/aspire-skills/pull/12) (draft).

            Updates the terminal skill.

            > [!NOTE]
            > The proposal is a draft. A microsoft/aspire-skills maintainer must review it before it is merged.
            """.ReplaceLineEndings("\n"),
            outcome.CommentBody);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task OutcomeRejectsAProposalThatIsNotADraftOnDev()
    {
        var outcome = await EvaluateAsync(
            AgentOutput(Notification("drafted")),
            "https://github.com/microsoft/aspire-skills/pull/12",
            new { number = 12, draft = false, @base = new { @ref = "dev" }, body = Marker42 });

        Assert.Equal("invalid", outcome.RenderKind);
        Assert.True(outcome.Failed);
        Assert.Equal(
            """
            <!-- pr-skills-check:notify-source-pr -->
            The skills check could not confirm its result. No skills proposal is linked from this comment.

            Workflow run: https://example.test/run
            """.ReplaceLineEndings("\n"),
            outcome.CommentBody);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task OutcomeFailsWhenADraftedResultHasNoProposal()
    {
        var outcome = await EvaluateAsync(AgentOutput(Notification("drafted")), createdPrUrl: "", createdPr: null);

        Assert.Equal("drafted_missing_pr", outcome.RenderKind);
        Assert.True(outcome.Failed);
        Assert.True(outcome.Comment);
    }

    [Theory]
    [InlineData("no_impact", false)]
    [InlineData("duplicate", false)]
    [InlineData("needs_triage", true)]
    [InlineData("draft_failed", true)]
    [RequiresTools(["node"])]
    public async Task OutcomeCommentsOnlyWhenTheSourceAuthorNeedsToAct(string result, bool comment)
    {
        var outcome = await EvaluateAsync(AgentOutput(Notification(result)), createdPrUrl: "", createdPr: null);

        Assert.Equal(result, outcome.RenderKind);
        Assert.False(outcome.Failed);
        Assert.Equal(comment, outcome.Comment);
        Assert.Equal(comment, outcome.CommentBody is not null);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task OutcomeFailsWithoutCommentingWhenTheNotificationIsMissing()
    {
        var outcome = await EvaluateAsync(new { items = Array.Empty<object>() }, createdPrUrl: "", createdPr: null);

        Assert.Equal("invalid", outcome.RenderKind);
        Assert.True(outcome.Failed);
        Assert.Null(outcome.CommentBody);
    }

    [Theory]
    [RequiresTools(["node"])]
    [InlineData("aspire-test[bot]", "Bot", "aspire-test", true, true)]
    [InlineData("aspire-test[bot]", "Bot", "aspire-test", false, false)]
    [InlineData("other[bot]", "Bot", "aspire-test", true, false)]
    [InlineData("maintainer", "User", "aspire-test", true, false)]
    [InlineData("aspire-test[bot]", "Bot", "", true, false)]
    public async Task OnlyMarkedStatusCommentsFromTheConfiguredBotAreEligibleForMinimizing(
        string login, string type, string botSlug, bool hasMarker, bool expected)
    {
        var body = hasMarker ? "<!-- pr-skills-check:notify-source-pr -->\nPrevious outcome" : "Unrelated comment";
        var result = await InvokeHarnessAsync<bool>("isPriorStatusComment", new { comment = new { user = new { login, type }, body }, botSlug });
        Assert.Equal(expected, result);
    }

    private static object AgentOutput(params object[] items) => new { items };

    private static object CreateItem(string body, string? baseBranch = null)
        => baseBranch is null
            ? new { type = "create_pull_request", title = "Update terminal skill", body, branch = "skills-42" }
            : new { type = "create_pull_request", title = "Update terminal skill", body, branch = "skills-42", @base = baseBranch };

    private static object Notification(string result, int sourcePr = 42, string summary = "Rationale.")
        => new { type = "notify_source_pr", source_pr_number = sourcePr, result, summary };

    private Task<GateResult> ValidateAsync(object agentOutput, object[] pulls)
        => InvokeHarnessAsync<GateResult>("validateCreateRequest", new { agentOutput, expectedSourcePr = 42, pulls });

    private Task<OutcomeResult> EvaluateAsync(object agentOutput, string createdPrUrl, object? createdPr)
        => InvokeHarnessAsync<OutcomeResult>("evaluateOutcome", new { agentOutput, expectedSourcePr = 42, createdPrUrl, createdPr });

    private async Task<T> InvokeHarnessAsync<T>(string operation, object payload)
    {
        var requestPath = Path.Combine(_workspace.Path, $"{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new { operation, payload }, s_jsonOptions));

        using var command = new NodeCommand(_output, "pr-skills-check");
        command.WithWorkingDirectory(RepoRoot.Path);

        var result = await command.ExecuteScriptAsync(_harnessPath, requestPath, _helperPath);
        Assert.Equal(0, result.ExitCode);

        var response = JsonSerializer.Deserialize<HarnessResponse<T>>(result.Output, s_jsonOptions);
        Assert.NotNull(response);
        return response!.Result;
    }

    private sealed record HarnessResponse<T>(T Result);

    private sealed record GateResult(bool Ok, string? Error);

    private sealed record OutcomeResult(
        [property: System.Text.Json.Serialization.JsonPropertyName("render_kind")] string RenderKind,
        bool Comment,
        bool Failed,
        [property: System.Text.Json.Serialization.JsonPropertyName("comment_body")] string? CommentBody);
}
