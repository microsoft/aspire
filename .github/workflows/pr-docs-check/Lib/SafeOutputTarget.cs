// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aspire.PrDocsCheck;

internal sealed class SafeOutputTargetException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Resolves the aspire.dev branch a <c>create_pull_request</c> safe output targets, cross-checking
/// gh-aw's canonical agent output, the raw safe-output JSONL, and the agent's
/// <c>notify_source_pr</c> intent so a model cannot redirect the docs PR.
/// </summary>
internal static partial class SafeOutputTarget
{
    public const long MaxPrNumber = 10_000_000;

    [GeneratedRegex(@"\A(?:main|release/[0-9]+\.[0-9]+(?:\.[0-9]+)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex TargetBranchRegex();

    [GeneratedRegex(@"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitRegex();

    public static IReadOnlyList<JsonNode?> GetItems(JsonNode? payload) => payload.GetArray("items");

    public static List<JsonNode> ItemsOfType(IEnumerable<JsonNode?> items, string type)
        => [.. items.OfType<JsonObject>().Where(item => item.Get("type").AsString() == type)];

    /// <summary>Validates a PR number: a JSON integer (not a bool or float) in 1..10,000,000.</summary>
    public static bool IsValidPrNumber(JsonNode? value, out long number)
        => value.TryGetInteger(out number) && number is > 0 and <= MaxPrNumber;

    public static string RequireTargetBranch(JsonNode? value, string fieldName)
    {
        var branch = value.AsString();
        if (branch is null || !TargetBranchRegex().IsMatch(branch))
        {
            throw new SafeOutputTargetException($"Invalid {fieldName}.");
        }

        return branch;
    }

    public static string Resolve(JsonNode? payload, long expectedSourcePrNumber, IReadOnlyList<JsonNode?>? rawSafeOutputs = null)
    {
        RequirePrNumber(expectedSourcePrNumber, "expected source PR number");

        var items = GetItems(payload);
        var createItems = ItemsOfType(items, "create_pull_request");
        if (createItems.Count != 1)
        {
            throw new SafeOutputTargetException(
                $"Expected exactly one canonical create_pull_request item, found {createItems.Count}.");
        }

        var notifications = ItemsOfType(items, "notify_source_pr");
        if (notifications.Count != 1)
        {
            throw new SafeOutputTargetException(
                $"Expected exactly one canonical notify_source_pr item for a drafted outcome, found {notifications.Count}.");
        }

        var notification = notifications[0];
        if (notification.Get("result").AsString() != "drafted")
        {
            throw new SafeOutputTargetException(
                "Canonical notify_source_pr result must be drafted when creating a pull request.");
        }

        var sourcePrNumberNode = notification.Get("source_pr_number");
        if (!IsValidPrNumber(sourcePrNumberNode, out var sourcePrNumber))
        {
            throw new SafeOutputTargetException(
                $"Invalid source_pr_number from canonical notify_source_pr: {Json.Describe(sourcePrNumberNode)}.");
        }

        if (sourcePrNumber != expectedSourcePrNumber)
        {
            throw new SafeOutputTargetException(
                $"Canonical notify_source_pr source_pr_number {sourcePrNumber} does not match triggering source PR {expectedSourcePrNumber}.");
        }

        var notificationTarget = RequireTargetBranch(notification.Get("target_branch"), "canonical notify_source_pr target_branch");

        // gh-aw canonical output normally records a supported base field as:
        //   {"type":"create_pull_request","base":"release/13.5",...}
        // In v0.86.2, canonicalization can strip the safe-output server's injected base metadata.
        // The raw JSONL retains that validated base and base commit:
        //   {"type":"create_pull_request","base_branch":"release/13.5",
        //    "base_commit":"aa2777825624f037a77160728939e36f7c788eff",...}
        var canonicalCandidates = GetBranchCandidates(createItems[0], "canonical create_pull_request");
        var rawTarget = rawSafeOutputs is null ? null : GetRawTarget(rawSafeOutputs);
        if (canonicalCandidates.Count == 0 && rawTarget is null)
        {
            throw new SafeOutputTargetException(
                "Canonical create_pull_request target branch is missing and raw safe-output metadata is unavailable.");
        }

        var canonicalTarget = canonicalCandidates.Count > 0 ? canonicalCandidates[0] : null;
        if (canonicalTarget is not null && rawTarget is not null && canonicalTarget != rawTarget)
        {
            throw new SafeOutputTargetException(
                $"Canonical create_pull_request target branch {canonicalTarget} does not match raw create_pull_request target branch {rawTarget}.");
        }

        var targetBranch = canonicalTarget ?? rawTarget!;
        var targetSource = canonicalTarget is not null ? "canonical create_pull_request" : "raw create_pull_request";
        if (targetBranch != notificationTarget)
        {
            throw new SafeOutputTargetException(
                $"{Text.Capitalize(targetSource)} target branch {targetBranch} does not match notify_source_pr target_branch {notificationTarget}.");
        }

        return targetBranch;
    }

    public static JsonNode? LoadPayload(string path)
    {
        try
        {
            return Json.ParseFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new SafeOutputTargetException($"Failed to read canonical agent output: {error.Message}", error);
        }
    }

    /// <summary>Parses gh-aw's raw safe-output JSONL: one JSON value per non-blank line.</summary>
    public static List<JsonNode?> LoadRawSafeOutputs(string path)
    {
        string contents;
        try
        {
            contents = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new SafeOutputTargetException($"Failed to read raw safe outputs: {error.Message}", error);
        }

        var items = new List<JsonNode?>();
        var lines = Text.SplitLines(contents);
        for (var i = 0; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                continue;
            }

            try
            {
                items.Add(JsonNode.Parse(lines[i]));
            }
            catch (JsonException error)
            {
                throw new SafeOutputTargetException(
                    $"Failed to parse raw safe outputs at line {i + 1}: {error.Message}", error);
            }
        }

        return items;
    }

    public static long ParseExpectedSourcePrNumber(string value)
    {
        if (!long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            throw new SafeOutputTargetException($"Invalid expected source PR number: {value}.");
        }

        RequirePrNumber(number, "expected source PR number");
        return number;
    }

    private static void RequirePrNumber(long value, string fieldName)
    {
        if (value is <= 0 or > MaxPrNumber)
        {
            throw new SafeOutputTargetException($"Invalid {fieldName}: {value}.");
        }
    }

    private static List<string> GetBranchCandidates(JsonNode item, string sourceName)
    {
        var candidates = new List<string>();
        foreach (var fieldName in (string[])["base", "base_branch"])
        {
            if (item.Has(fieldName))
            {
                candidates.Add(RequireTargetBranch(item.Get(fieldName), $"{sourceName} {fieldName}"));
            }
        }

        if (candidates.Count == 2 && candidates[0] != candidates[1])
        {
            throw new SafeOutputTargetException($"{Text.Capitalize(sourceName)} base and base_branch disagree.");
        }

        return candidates;
    }

    private static string GetRawTarget(IReadOnlyList<JsonNode?> rawSafeOutputs)
    {
        var rawCreateItems = ItemsOfType(rawSafeOutputs, "create_pull_request");
        if (rawCreateItems.Count != 1)
        {
            throw new SafeOutputTargetException(
                $"Expected exactly one raw create_pull_request item, found {rawCreateItems.Count}.");
        }

        var rawCreateItem = rawCreateItems[0];
        var baseCommit = rawCreateItem.Get("base_commit").AsString();
        if (baseCommit is null || !CommitRegex().IsMatch(baseCommit))
        {
            throw new SafeOutputTargetException("Raw create_pull_request base_commit is invalid.");
        }

        var candidates = GetBranchCandidates(rawCreateItem, "raw create_pull_request");
        if (candidates.Count == 0)
        {
            throw new SafeOutputTargetException("Raw create_pull_request target branch is missing.");
        }

        return candidates[0];
    }
}

internal sealed partial class Cli
{
    /// <summary>
    /// <c>resolve-safe-output-target.cs --agent-output --raw-safe-outputs --github-output
    /// --expected-source-pr-number</c>: appends <c>branch=&lt;target&gt;</c> to the GitHub output file.
    /// </summary>
    public int RunResolveSafeOutputTarget(IReadOnlyList<string> args)
    {
        if (!TryParseOptions(args, ["--agent-output", "--raw-safe-outputs", "--github-output", "--expected-source-pr-number"], out var options)
            || options.Count != 4)
        {
            return UsageError("resolve-safe-output-target.cs --agent-output <path> --raw-safe-outputs <path> --github-output <path> --expected-source-pr-number <n>");
        }

        try
        {
            var payload = SafeOutputTarget.LoadPayload(options["--agent-output"]);
            var rawSafeOutputs = SafeOutputTarget.LoadRawSafeOutputs(options["--raw-safe-outputs"]);
            var expected = SafeOutputTarget.ParseExpectedSourcePrNumber(options["--expected-source-pr-number"]);
            var branch = SafeOutputTarget.Resolve(payload, expected, rawSafeOutputs);
            File.AppendAllText(options["--github-output"], $"branch={branch}\n");
        }
        catch (SafeOutputTargetException error)
        {
            WriteLine(StandardError, $"ERROR: {error.Message}");
            return Failure;
        }

        return Success;
    }
}
