#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs
#:include Lib/SafeOutputTarget.cs

using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.PrDocsCheck;

var agentOutputOption = new Option<string>("--agent-output") { Required = true, Description = "gh-aw canonical agent output (agent_output.json)." };
var rawSafeOutputsOption = new Option<string?>("--raw-safe-outputs") { Description = "gh-aw raw safe-output JSONL; read only when a PR was created." };
var createdPrUrlOption = new Option<string>("--created-pr-url") { DefaultValueFactory = _ => "", Description = "Docs PR URL reported by the safe-outputs job, if any." };
var createdPrBaseOption = new Option<string>("--created-pr-base") { DefaultValueFactory = _ => "", Description = "Base branch of the created docs PR, if any." };
var expectedSourcePrNumberOption = new Option<long?>("--expected-source-pr-number") { Description = "PR number that triggered the run. Required unless --write-side-effect-outcome is used." };
var githubEventPathOption = new Option<string?>("--github-event-path") { Description = "Workflow event payload; required with --write-side-effect-outcome." };
var sideEffectOutcomeOption = new Option<string?>("--write-side-effect-outcome") { Description = "Write which trusted side effects may run instead of failing on an inconclusive outcome." };

var command = new RootCommand("Validates the documentation outcome and decides which trusted side effects may run.")
{
    agentOutputOption,
    rawSafeOutputsOption,
    createdPrUrlOption,
    createdPrBaseOption,
    expectedSourcePrNumberOption,
    githubEventPathOption,
    sideEffectOutcomeOption,
};

command.SetAction(parseResult =>
{
    var agentOutput = parseResult.GetRequiredValue(agentOutputOption);
    var createdPrUrl = parseResult.GetValue(createdPrUrlOption) ?? "";
    var createdPrBase = parseResult.GetValue(createdPrBaseOption) ?? "";
    var rawSafeOutputsPath = parseResult.GetValue(rawSafeOutputsOption);

    // Raw safe outputs only matter when a PR was created; skip reading them otherwise.
    List<JsonNode?>? LoadRawSafeOutputs()
        => createdPrUrl.Trim().Length > 0 && rawSafeOutputsPath is not null
            ? SafeOutputTarget.LoadRawSafeOutputs(rawSafeOutputsPath)
            : null;

    if (parseResult.GetValue(sideEffectOutcomeOption) is { } outcomePath)
    {
        if (parseResult.GetValue(githubEventPathOption) is not { } eventPath)
        {
            Text.WriteLine(Console.Error, "ERROR: --github-event-path is required with --write-side-effect-outcome");
            return 2;
        }

        JsonObject outcome;
        try
        {
            var expected = OutcomeValidator.LoadExpectedSourcePrNumber(eventPath);
            var payload = OutcomeValidator.LoadPayload(agentOutput);
            outcome = OutcomeValidator.BuildSideEffectOutcome(payload, createdPrUrl, expected, createdPrBase, LoadRawSafeOutputs());
        }
        catch (Exception error) when (error is OutcomeValidationException or SafeOutputTargetException)
        {
            outcome = new JsonObject
            {
                ["allow_comment"] = false,
                ["allow_people"] = false,
                ["diagnostic"] = error.Message,
                ["render_kind"] = "invalid",
            };
        }

        Text.WriteUtf8(outcomePath, Json.Serialize(outcome, indented: false));
        return 0;
    }

    if (parseResult.GetValue(expectedSourcePrNumberOption) is not { } expectedSourcePrNumber)
    {
        Text.WriteLine(Console.Error, "ERROR: --expected-source-pr-number is required");
        return 2;
    }

    try
    {
        var payload = OutcomeValidator.LoadPayload(agentOutput);
        Text.WriteLine(Console.Out, OutcomeValidator.Validate(payload, createdPrUrl, expectedSourcePrNumber, createdPrBase, LoadRawSafeOutputs()));
        return 0;
    }
    catch (Exception error) when (error is OutcomeValidationException or SafeOutputTargetException)
    {
        // A workflow command, so the failure is annotated on the run summary.
        Text.WriteLine(Console.Out, $"::error::{OutcomeValidator.EncodeWorkflowCommandData(error.Message)}");
        return 1;
    }
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();

internal sealed class OutcomeValidationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Confirms that the agent's <c>notify_source_pr</c> intent agrees with what the safe-output jobs
/// actually did, and derives which trusted side effects (source PR comment, people assignment)
/// the notify job may perform.
/// </summary>
internal static partial class OutcomeValidator
{
    [GeneratedRegex(@"\Ahttps://github\.com/microsoft/aspire\.dev/pull/[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex CreatedPrUrlRegex();

    /// <summary>
    /// Escapes text for a GitHub Actions workflow command such as <c>::error::message</c>.
    /// https://docs.github.com/actions/reference/workflows-and-actions/workflow-commands
    /// </summary>
    public static string EncodeWorkflowCommandData(string value)
        => value.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");

    public static string Validate(
        JsonNode? payload,
        string createdPrUrl,
        long expectedSourcePrNumber,
        string createdPrBase = "",
        IReadOnlyList<JsonNode?>? rawSafeOutputs = null)
    {
        var item = ValidateAgentAssociation(payload, expectedSourcePrNumber);

        var result = Json.ToText(item.Get("result")).Trim().ToLowerInvariant();
        createdPrUrl = createdPrUrl.Trim();
        var hasCreatedPr = createdPrUrl.Length > 0;
        switch (result)
        {
            case "drafted" when hasCreatedPr:
                ValidateDraftedBaseContract(payload, expectedSourcePrNumber, createdPrUrl, createdPrBase, rawSafeOutputs);
                return $"Confirmed drafted documentation PR: {createdPrUrl}";
            case "skipped" when HasCreatePullRequest(payload):
                throw new OutcomeValidationException(
                    "The agent reported no documentation was needed, but also requested a docs PR.");
            case "skipped" when !hasCreatedPr:
                return "Confirmed that no documentation update is needed.";
            case "draft_failed" when hasCreatedPr:
                throw new OutcomeValidationException(
                    $"The agent reported documentation drafting failed, but safe outputs created {createdPrUrl}.");
            case "draft_failed":
                throw new OutcomeValidationException("Documentation was required, but no docs PR was created.");
            case "drafted":
                throw new OutcomeValidationException(
                    "The agent reported documentation as drafted, but safe outputs did not create a docs PR.");
            case "skipped":
                throw new OutcomeValidationException(
                    $"The agent reported no documentation was needed, but safe outputs created {createdPrUrl}.");
            default:
                throw new OutcomeValidationException(
                    $"Agent returned unsupported documentation result: {(result.Length > 0 ? result : "(empty)")}.");
        }
    }

    /// <summary>
    /// Reads the triggering source PR number from the workflow event: <c>pull_request.number</c>
    /// for <c>pull_request</c> events, else the <c>pr_number</c> input of a manual dispatch.
    /// </summary>
    public static long LoadExpectedSourcePrNumber(string eventPath)
    {
        var workflowEvent = LoadPayload(eventPath);
        if (workflowEvent is not JsonObject)
        {
            throw new OutcomeValidationException("Workflow event payload must be a JSON object.");
        }

        var rawNumber = workflowEvent.Get("pull_request").Get("number");
        if (rawNumber is null)
        {
            rawNumber = workflowEvent.Get("inputs").Get("pr_number");
            // workflow_dispatch inputs arrive as strings, e.g. {"inputs":{"pr_number":"16939"}}.
            if (rawNumber.AsString() is { } text && text.Trim() is { Length: > 0 } trimmed && trimmed.All(char.IsAsciiDigit))
            {
                rawNumber = JsonNode.Parse(trimmed.TrimStart('0') is { Length: > 0 } digits ? digits : "0");
            }
        }

        return RequirePrNumber(rawNumber, "triggering source PR number");
    }

    public static JsonObject BuildSideEffectOutcome(
        JsonNode? payload,
        string createdPrUrl,
        long expectedSourcePrNumber,
        string createdPrBase,
        IReadOnlyList<JsonNode?>? rawSafeOutputs = null)
    {
        var outcome = new JsonObject
        {
            ["allow_comment"] = false,
            ["allow_people"] = false,
            ["diagnostic"] = "",
            ["render_kind"] = "invalid",
            ["source_pr_number"] = expectedSourcePrNumber,
            ["summary"] = "",
            ["target_branch"] = "",
        };

        JsonNode item;
        try
        {
            item = ValidateAgentAssociation(payload, expectedSourcePrNumber);
        }
        catch (Exception error) when (error is OutcomeValidationException or SafeOutputTargetException)
        {
            outcome["diagnostic"] = error.Message;
            // Missing or duplicate notifications can safely render a generic warning on the
            // trusted event PR. A sole invalid/mismatched association cannot.
            outcome["allow_comment"] = Notifications(payload).Count != 1;
            return outcome;
        }

        outcome["allow_comment"] = true;
        outcome["summary"] = Json.ToText(item.Get("summary"));
        outcome["target_branch"] = Json.ToText(item.Get("target_branch"));

        var result = Json.ToText(item.Get("result")).Trim().ToLowerInvariant();
        createdPrUrl = createdPrUrl.Trim();
        try
        {
            Validate(payload, createdPrUrl, expectedSourcePrNumber, createdPrBase, rawSafeOutputs);
        }
        catch (Exception error) when (error is OutcomeValidationException or SafeOutputTargetException)
        {
            outcome["diagnostic"] = error.Message;
            if (result == "drafted" && createdPrUrl.Length == 0)
            {
                outcome["render_kind"] = "drafted_missing_pr";
                // gh-aw's `fallback-as-issue` may have opened a docs issue in place of the PR.
                // People are still applied to it; the notify job locates that issue by this
                // run's URL and does nothing when there is none.
                outcome["allow_people"] = true;
            }
            else if (result == "draft_failed" && createdPrUrl.Length == 0)
            {
                outcome["render_kind"] = "draft_failed";
            }

            return outcome;
        }

        outcome["render_kind"] = result;
        outcome["allow_people"] = result == "drafted";
        return outcome;
    }

    public static JsonNode? LoadPayload(string path)
    {
        try
        {
            return Json.ParseFile(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new OutcomeValidationException($"Agent output file not found at {path}.", error);
        }
        catch (JsonException error)
        {
            throw new OutcomeValidationException($"Failed to parse agent output: {error.Message}.", error);
        }
    }

    private static List<JsonNode> Notifications(JsonNode? payload)
        => SafeOutputTarget.ItemsOfType(SafeOutputTarget.GetItems(payload), "notify_source_pr");

    private static long RequirePrNumber(JsonNode? value, string fieldName)
        => SafeOutputTarget.IsValidPrNumber(value, out var number)
            ? number
            : throw new OutcomeValidationException($"Invalid {fieldName}: {Json.Describe(value)}.");

    private static JsonNode ValidateAgentAssociation(JsonNode? payload, long expectedSourcePrNumber)
    {
        if (expectedSourcePrNumber is <= 0 or > SafeOutputTarget.MaxPrNumber)
        {
            throw new OutcomeValidationException($"Invalid expected source PR number: {expectedSourcePrNumber}.");
        }

        var notifications = Notifications(payload);
        if (notifications.Count != 1)
        {
            throw new OutcomeValidationException(
                $"Expected exactly one notify_source_pr item, found {notifications.Count}.");
        }

        var item = notifications[0];
        var sourcePrNumber = RequirePrNumber(item.Get("source_pr_number"), "source_pr_number from agent");
        if (sourcePrNumber != expectedSourcePrNumber)
        {
            throw new OutcomeValidationException(
                $"Agent source_pr_number {sourcePrNumber} does not match triggering source PR {expectedSourcePrNumber}.");
        }

        return item;
    }

    private static bool HasCreatePullRequest(JsonNode? payload)
        => SafeOutputTarget.ItemsOfType(SafeOutputTarget.GetItems(payload), "create_pull_request").Count > 0;

    private static void ValidateDraftedBaseContract(
        JsonNode? payload,
        long expectedSourcePrNumber,
        string createdPrUrl,
        string createdPrBase,
        IReadOnlyList<JsonNode?>? rawSafeOutputs)
    {
        if (!CreatedPrUrlRegex().IsMatch(createdPrUrl))
        {
            throw new OutcomeValidationException(
                "Safe outputs returned an invalid microsoft/aspire.dev pull request URL.");
        }

        string resolvedBase;
        string actualBase;
        try
        {
            resolvedBase = SafeOutputTarget.Resolve(payload, expectedSourcePrNumber, rawSafeOutputs);
            actualBase = SafeOutputTarget.RequireTargetBranch(createdPrBase, "drafted PR base branch");
        }
        catch (SafeOutputTargetException error)
        {
            throw new OutcomeValidationException(error.Message, error);
        }

        if (actualBase != resolvedBase)
        {
            throw new OutcomeValidationException(
                $"Drafted PR base branch {actualBase} does not match resolved create_pull_request target branch {resolvedBase}.");
        }
    }
}
