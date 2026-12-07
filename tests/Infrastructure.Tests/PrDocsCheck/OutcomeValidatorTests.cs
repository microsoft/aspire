// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.PrDocsCheck;
using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Tests for the pr-docs-check <c>validate-outcome</c> command, which confirms that the agent's
/// <c>notify_source_pr</c> intent agrees with what the safe-output jobs did and decides which
/// trusted side effects the notify job may perform.
/// </summary>
public sealed class OutcomeValidatorTests(ITestOutputHelper output)
{
    private const long ExpectedSourcePrNumber = 18868;
    private const string CreatedPrUrl = "https://github.com/microsoft/aspire.dev/pull/1447";

    [Fact]
    public void DraftedWithCurrentBasePasses()
    {
        var message = OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem()),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5",
            [RawCreatePullRequestItem()]);

        Assert.Equal($"Confirmed drafted documentation PR: {CreatedPrUrl}", message);
    }

    [Fact]
    public void DraftedWithLegacyBaseBranchPasses()
    {
        var message = OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem(("base_branch", "release/13.5"))),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.Equal($"Confirmed drafted documentation PR: {CreatedPrUrl}", message);
    }

    [Fact]
    public void DraftedWithAgreeingBaseFieldsPasses()
    {
        var message = OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem(("base", "release/13.5"), ("base_branch", "release/13.5"))),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.Equal($"Confirmed drafted documentation PR: {CreatedPrUrl}", message);
    }

    [Fact]
    public void DraftedWithoutCreateBaseUsesRawTarget()
    {
        var createItem = CreatePullRequestItem();
        createItem.Remove("base");

        var message = OutcomeValidator.Validate(
            DraftedPayload(createItem),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5",
            [RawCreatePullRequestItem()]);

        Assert.Equal($"Confirmed drafted documentation PR: {CreatedPrUrl}", message);
    }

    [Fact]
    public void DraftedWithDisagreeingBaseFieldsFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem(("base", "release/13.5"), ("base_branch", "main"))),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5"));

        Assert.Equal("Canonical create_pull_request base and base_branch disagree.", error.Message);
    }

    [Theory]
    [InlineData("""{"base":"release/latest"}""")]
    [InlineData("""{"base":13.5}""")]
    [InlineData("""{"base_branch":"release/latest"}""")]
    [InlineData("""{"base_branch":13.5}""")]
    [InlineData("""{"base":"release/latest","base_branch":"release/13.5"}""")]
    [InlineData("""{"base":"release/13.5","base_branch":"release/latest"}""")]
    public void DraftedWithInvalidCanonicalTargetFails(string targetFields)
    {
        var createItem = CreatePullRequestItem();
        createItem.Remove("base");
        foreach (var (name, value) in JsonNode.Parse(targetFields)!.AsObject())
        {
            createItem[name] = value?.DeepClone();
        }

        Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            DraftedPayload(createItem),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5"));
    }

    [Fact]
    public void DraftedWithDuplicateCreateItemsFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem(), CreatePullRequestItem()),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5"));

        Assert.Equal("Expected exactly one canonical create_pull_request item, found 2.", error.Message);
    }

    [Fact]
    public void DraftedWithActualBaseMismatchFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            DraftedPayload(CreatePullRequestItem()),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "main"));

        Assert.Equal(
            "Drafted PR base branch main does not match resolved create_pull_request target branch release/13.5.",
            error.Message);
    }

    [Fact]
    public void DraftedWithNotificationTargetMismatchFails()
    {
        var payload = Payload("drafted", targetBranch: "main");
        payload["items"]!.AsArray().Add(CreatePullRequestItem());

        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            payload,
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5"));

        Assert.Equal(
            "Canonical create_pull_request target branch release/13.5 does not match notify_source_pr target_branch main.",
            error.Message);
    }

    [Fact]
    public void SkippedWithoutCreatedPrPasses()
    {
        var message = OutcomeValidator.Validate(Payload(), "", ExpectedSourcePrNumber);

        Assert.Equal("Confirmed that no documentation update is needed.", message);
    }

    [Fact]
    public void MissingNotificationFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            new JsonObject { ["items"] = new JsonArray() },
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Expected exactly one notify_source_pr item, found 0.", error.Message);
    }

    [Fact]
    public void MalformedItemsFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            new JsonObject { ["items"] = "not-a-list" },
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Expected exactly one notify_source_pr item, found 0.", error.Message);
    }

    [Fact]
    public void DuplicateNotificationsFail()
    {
        var payload = Payload();
        var items = payload["items"]!.AsArray();
        items.Add(items[0]!.DeepClone());

        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(payload, "", ExpectedSourcePrNumber));

        Assert.Equal("Expected exactly one notify_source_pr item, found 2.", error.Message);
    }

    [Fact]
    public void IntegralFloatSourcePrNumberFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload(sourcePrNumber: JsonNode.Parse("18868.0")),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Invalid source_pr_number from agent: 18868.0.", error.Message);
    }

    [Fact]
    public void DraftFailedFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload("draft_failed"),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Documentation was required, but no docs PR was created.", error.Message);
    }

    [Fact]
    public void DraftFailedWithCreatedPrReportsContradiction()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload("draft_failed"),
            CreatedPrUrl,
            ExpectedSourcePrNumber));

        Assert.Equal(
            $"The agent reported documentation drafting failed, but safe outputs created {CreatedPrUrl}.",
            error.Message);
    }

    [Fact]
    public void DraftedWithoutCreatedPrFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload("drafted"),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal(
            "The agent reported documentation as drafted, but safe outputs did not create a docs PR.",
            error.Message);
    }

    [Fact]
    public void SkippedWithCreatedPrFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload(),
            CreatedPrUrl,
            ExpectedSourcePrNumber));

        Assert.Equal(
            $"The agent reported no documentation was needed, but safe outputs created {CreatedPrUrl}.",
            error.Message);
    }

    [Fact]
    public void SkippedWithCreatePullRequestItemFailsWithoutCreatedUrl()
    {
        var payload = Payload();
        payload["items"]!.AsArray().Add(CreatePullRequestItem());

        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(payload, "", ExpectedSourcePrNumber));

        Assert.Equal(
            "The agent reported no documentation was needed, but also requested a docs PR.",
            error.Message);
    }

    [Fact]
    public void UnknownResultFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload("unknown"),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Agent returned unsupported documentation result: unknown.", error.Message);
    }

    [Fact]
    public void EmptyResultFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload(""),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Agent returned unsupported documentation result: (empty).", error.Message);
    }

    [Fact]
    public void BooleanSourcePrNumberFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload(sourcePrNumber: true),
            "",
            ExpectedSourcePrNumber));

        Assert.Equal("Invalid source_pr_number from agent: True.", error.Message);
    }

    [Fact]
    public void MismatchedSourcePrNumberFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(
            Payload(),
            "",
            ExpectedSourcePrNumber + 1));

        Assert.Equal("Agent source_pr_number 18868 does not match triggering source PR 18869.", error.Message);
    }

    [Fact]
    public void InvalidExpectedSourcePrNumberFails()
    {
        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.Validate(Payload(), "", 0));

        Assert.Equal("Invalid expected source PR number: 0.", error.Message);
    }

    [Fact]
    public void LoadPayloadReportsMissingFile()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var missingPath = Path.Combine(workspace.Path, "missing.json");

        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.LoadPayload(missingPath));

        Assert.Equal($"Agent output file not found at {missingPath}.", error.Message);
    }

    [Fact]
    public void LoadPayloadReportsMalformedJson()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = Path.Combine(workspace.Path, "agent_output.json");
        File.WriteAllText(outputPath, "{");

        var error = Assert.Throws<OutcomeValidationException>(() => OutcomeValidator.LoadPayload(outputPath));

        Assert.StartsWith("Failed to parse agent output: ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadPayloadReadsValidJson()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var expected = Payload();
        var outputPath = Path.Combine(workspace.Path, "agent_output.json");
        File.WriteAllText(outputPath, expected.ToJsonString());

        Assert.True(JsonNode.DeepEquals(expected, OutcomeValidator.LoadPayload(outputPath)));
    }

    [Fact]
    public void LoadExpectedSourcePrNumberReadsPullRequestEvent()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var eventPath = Path.Combine(workspace.Path, "event.json");
        File.WriteAllText(eventPath, new JsonObject { ["pull_request"] = new JsonObject { ["number"] = ExpectedSourcePrNumber } }.ToJsonString());

        Assert.Equal(ExpectedSourcePrNumber, OutcomeValidator.LoadExpectedSourcePrNumber(eventPath));
    }

    [Fact]
    public void LoadExpectedSourcePrNumberReadsDispatchEvent()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var eventPath = Path.Combine(workspace.Path, "event.json");
        File.WriteAllText(eventPath, new JsonObject { ["inputs"] = new JsonObject { ["pr_number"] = $" {ExpectedSourcePrNumber} " } }.ToJsonString());

        Assert.Equal(ExpectedSourcePrNumber, OutcomeValidator.LoadExpectedSourcePrNumber(eventPath));
    }

    [Fact]
    public void ValidDraftAllowsCommentAndPeople()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            DraftedPayload(CreatePullRequestItem()),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.True(Flag(outcome, "allow_people"));
        Assert.Equal("drafted", StringValue(outcome, "render_kind"));
        Assert.Equal(ExpectedSourcePrNumber, outcome["source_pr_number"]!.GetValue<long>());
    }

    [Fact]
    public void WrongBaseDraftAllowsOnlyGenericWarning()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            DraftedPayload(CreatePullRequestItem()),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "main");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("invalid", StringValue(outcome, "render_kind"));
        Assert.Equal(
            "Drafted PR base branch main does not match resolved create_pull_request target branch release/13.5.",
            StringValue(outcome, "diagnostic"));
    }

    [Fact]
    public void SkippedWithoutPrAllowsSuccessComment()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(Payload(), "", ExpectedSourcePrNumber, "");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("skipped", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void DraftedWithoutPrAllowsPeopleForFallbackIssue()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            DraftedPayload(CreatePullRequestItem()),
            "",
            ExpectedSourcePrNumber,
            "");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.True(Flag(outcome, "allow_people"));
        Assert.Equal("drafted_missing_pr", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void DuplicateNotificationsAllowOnlyGenericWarning()
    {
        var payload = Payload("drafted");
        var items = payload["items"]!.AsArray();
        items.Add(items[0]!.DeepClone());

        var outcome = OutcomeValidator.BuildSideEffectOutcome(payload, CreatedPrUrl, ExpectedSourcePrNumber, "release/13.5");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("invalid", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void MismatchedSourceIdentityAllowsNoSideEffects()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            Payload(sourcePrNumber: ExpectedSourcePrNumber + 1),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.False(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
    }

    [Fact]
    public void IntegralFloatSourceIdentityAllowsNoSideEffects()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            Payload(sourcePrNumber: JsonNode.Parse("18868.0")),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.False(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
    }

    [Fact]
    public void SkippedCreateRequestAllowsOnlyGenericWarning()
    {
        var payload = Payload();
        payload["items"]!.AsArray().Add(CreatePullRequestItem());

        var outcome = OutcomeValidator.BuildSideEffectOutcome(payload, "", ExpectedSourcePrNumber, "");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("invalid", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void DraftFailedWithCreatedPrAllowsOnlyGenericWarning()
    {
        var outcome = OutcomeValidator.BuildSideEffectOutcome(
            Payload("draft_failed"),
            CreatedPrUrl,
            ExpectedSourcePrNumber,
            "release/13.5");

        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("invalid", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void CliReturnsZeroForSuccess()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = WritePayload(workspace, Payload());

        var result = RunCli(workspace, "--agent-output", outputPath, "--expected-source-pr-number", ExpectedSourcePrNumberText);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Confirmed that no documentation update is needed.\n", result.Stdout);
        Assert.Equal("", result.Stderr);
    }

    [Fact]
    public void CliReturnsNonZeroForFailure()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = WritePayload(workspace, Payload("draft_failed"));

        var result = RunCli(workspace, "--agent-output", outputPath, "--expected-source-pr-number", ExpectedSourcePrNumberText);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("::error::Documentation was required, but no docs PR was created.\n", result.Stdout);
    }

    [Fact]
    public void CliSideEffectOutcomeRejectsWrongActualBase()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = WritePayload(workspace, DraftedPayload(CreatePullRequestItem()));
        var eventPath = Path.Combine(workspace.Path, "event.json");
        File.WriteAllText(eventPath, new JsonObject { ["pull_request"] = new JsonObject { ["number"] = ExpectedSourcePrNumber } }.ToJsonString());
        var sideEffectPath = Path.Combine(workspace.Path, "side-effect.json");

        var result = RunCli(
            workspace,
            "--agent-output", outputPath,
            "--created-pr-url", CreatedPrUrl,
            "--created-pr-base", "main",
            "--github-event-path", eventPath,
            "--write-side-effect-outcome", sideEffectPath);

        Assert.Equal(0, result.ExitCode);
        var outcome = JsonNode.Parse(File.ReadAllText(sideEffectPath))!.AsObject();
        Assert.True(Flag(outcome, "allow_comment"));
        Assert.False(Flag(outcome, "allow_people"));
        Assert.Equal("invalid", StringValue(outcome, "render_kind"));
    }

    [Fact]
    public void CliEncodesWorkflowCommandData()
    {
        // The result is model-controlled text echoed into a `::error::` workflow command, so CR, LF,
        // and % must be escaped to stop it from injecting a second command.
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = WritePayload(workspace, Payload("invalid%\r\n::warning::injected"));

        var result = RunCli(workspace, "--agent-output", outputPath, "--expected-source-pr-number", ExpectedSourcePrNumberText);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            "::error::Agent returned unsupported documentation result: invalid%25%0D%0A::warning::injected.\n",
            result.Stdout);
        Assert.Equal("", result.Stderr);
        Assert.Equal("invalid%25%0D%0Avalue", OutcomeValidator.EncodeWorkflowCommandData("invalid%\r\nvalue"));
    }

    private static string ExpectedSourcePrNumberText => ExpectedSourcePrNumber.ToString(CultureInfo.InvariantCulture);

    private static (int ExitCode, string Stdout, string Stderr) RunCli(TemporaryWorkspace workspace, params string[] options)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = new Cli(stdout, stderr, _ => null, workspace.Path).RunValidateOutcome(options);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string WritePayload(TemporaryWorkspace workspace, JsonObject payload)
    {
        var outputPath = Path.Combine(workspace.Path, "agent_output.json");
        File.WriteAllText(outputPath, payload.ToJsonString());
        return outputPath;
    }

    private static bool Flag(JsonObject outcome, string name) => outcome[name]!.GetValue<bool>();

    private static string StringValue(JsonObject outcome, string name) => outcome[name]!.GetValue<string>();

    private static JsonObject Payload(JsonNode? result = null, JsonNode? sourcePrNumber = null, JsonNode? targetBranch = null) => new()
    {
        ["items"] = new JsonArray(new JsonObject
        {
            ["type"] = "notify_source_pr",
            ["source_pr_number"] = sourcePrNumber ?? ExpectedSourcePrNumber,
            ["result"] = result ?? "skipped",
            ["target_branch"] = targetBranch ?? "",
        }),
    };

    private static JsonObject DraftedPayload(params JsonObject[] createItems)
    {
        var payload = Payload("drafted", targetBranch: "release/13.5");
        foreach (var item in createItems)
        {
            payload["items"]!.AsArray().Add(item);
        }

        return payload;
    }

    private static JsonObject CreatePullRequestItem(params (string Name, JsonNode? Value)[] targetFields)
    {
        var item = new JsonObject
        {
            ["type"] = "create_pull_request",
            ["title"] = "Draft docs",
            ["body"] = "Docs",
        };
        foreach (var (name, value) in targetFields.Length > 0 ? targetFields : [("base", "release/13.5")])
        {
            item[name] = value;
        }

        return item;
    }

    private static JsonObject RawCreatePullRequestItem() => new()
    {
        ["type"] = "create_pull_request",
        ["base_branch"] = "release/13.5",
        ["base_commit"] = "aa2777825624f037a77160728939e36f7c788eff",
    };
}
