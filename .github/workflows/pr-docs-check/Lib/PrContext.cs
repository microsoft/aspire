// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aspire.PrDocsCheck;

/// <summary>
/// Builds <c>.pr-docs-check/pr.json</c>, a compact projection of the source PR that the agent
/// reads in Step 1 instead of gathering it with several GitHub tool calls. The inputs are the
/// same <c>GET /repos/microsoft/aspire/pulls/{N}</c> and paginated <c>.../files</c> payloads the
/// signal computation already fetched.
/// </summary>
/// <remarks>
/// Diff hunks (<c>patch</c>) are intentionally omitted: they are only needed on the rare
/// doc-drafting path, and embedding them would bloat the context the agent re-sends every turn.
/// </remarks>
internal static partial class PrContext
{
    // GitHub's issue-closing keywords, case-insensitive, with an optional ':' after the keyword
    // and an optional `owner/repo` before the `#N`. The target-branch resolver and pr.json use
    // this same pattern so the agent sees the linked issues that picked the docs branch.
    //
    // Examples it must accept:
    //   Fixes #123
    //   Fixes: #123
    //   Closes microsoft/aspire#456
    //   Resolves: microsoft/aspire#789
    //
    // https://docs.github.com/en/issues/tracking-your-work-with-issues/linking-a-pull-request-to-an-issue#linking-a-pull-request-to-an-issue-using-a-keyword
    [GeneratedRegex(
        @"\b(close[sd]?|fix(?:es|ed)?|resolve[sd]?)\s*:?\s+(?:([A-Za-z0-9._-]+/[A-Za-z0-9._-]+))?#(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkedIssueRegex();

    /// <summary>
    /// Returns same-repository (microsoft/aspire) linked issue numbers in order, de-duplicated by
    /// their written form. Cross-repository references are dropped because they don't describe
    /// this repository's change. Numbers are normalized to ASCII digits because <c>\d</c> also
    /// matches other Unicode decimal digits.
    /// </summary>
    public static List<string> ExtractLinkedIssueNumbers(string? body)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new List<string>();
        foreach (Match match in LinkedIssueRegex().Matches(body ?? ""))
        {
            var repository = match.Groups[2].Success ? match.Groups[2].Value.ToLowerInvariant() : "microsoft/aspire";
            if (repository != "microsoft/aspire")
            {
                continue;
            }

            var written = match.Groups[3].Value;
            if (!seen.Add(written))
            {
                continue;
            }

            numbers.Add(NormalizeDigits(written));
        }

        return numbers;
    }

    public static JsonObject BuildContext(JsonNode? pr, IReadOnlyList<JsonNode?> files)
    {
        var user = pr.Get("user");
        var milestoneTitle = pr.Get("milestone").GetString("title");

        var changedFiles = new JsonArray();
        foreach (var file in files)
        {
            changedFiles.Add(new JsonObject
            {
                ["filename"] = file.Get("filename")?.DeepClone(),
                ["status"] = file.Get("status")?.DeepClone(),
                ["additions"] = file.Has("additions") ? file.Get("additions")?.DeepClone() : 0,
                ["deletions"] = file.Has("deletions") ? file.Get("deletions")?.DeepClone() : 0,
            });
        }

        var body = pr.GetString("body");
        return new JsonObject
        {
            ["number"] = pr.Get("number")?.DeepClone(),
            ["title"] = pr.GetString("title"),
            ["body"] = body,
            ["author"] = new JsonObject
            {
                ["login"] = user.GetString("login"),
                // "User" or "Bot"; Step 2 uses this to recognize Copilot-authored PRs.
                ["type"] = user.GetString("type"),
            },
            ["base_ref"] = pr.Get("base").GetString("ref"),
            ["milestone"] = milestoneTitle.Length > 0 ? milestoneTitle : null,
            ["labels"] = NonEmptyStrings(pr.GetArray("labels"), "name"),
            ["assignees"] = NonEmptyStrings(pr.GetArray("assignees"), "login"),
            ["linked_issues"] = new JsonArray([.. ExtractLinkedIssueNumbers(body).Select(n => JsonNode.Parse(n))]),
            ["changed_file_count"] = changedFiles.Count,
            ["changed_files"] = changedFiles,
        };
    }

    private static JsonArray NonEmptyStrings(IReadOnlyList<JsonNode?> items, string key)
        => new([.. items.Select(item => item.GetString(key)).Where(value => value.Length > 0).Select(value => (JsonNode)value)]);

    private static string NormalizeDigits(string digits)
    {
        var builder = new StringBuilder(digits.Length);
        foreach (var c in digits)
        {
            builder.Append((char)('0' + (int)char.GetNumericValue(c)));
        }

        // Strip leading zeros so the value is a valid JSON number literal.
        var normalized = builder.ToString().TrimStart('0');
        return normalized.Length > 0 ? normalized : "0";
    }
}

internal sealed partial class Cli
{
    /// <summary><c>linked-issues.cs &lt;pr.json&gt;</c>: prints same-repo linked issue numbers, one per line.</summary>
    public int RunLinkedIssues(IReadOnlyList<string> args)
    {
        if (args is not [var prPath])
        {
            return UsageError("linked-issues.cs <pr.json>");
        }

        foreach (var number in PrContext.ExtractLinkedIssueNumbers(Json.ParseFile(prPath).GetString("body")))
        {
            WriteLine(StandardOutput, number);
        }

        return Success;
    }

    /// <summary><c>pr-context.cs &lt;pr.json&gt; &lt;files.json&gt; &lt;out.json&gt;</c>: writes pr.json for the agent.</summary>
    public int RunPrContext(IReadOnlyList<string> args)
    {
        if (args is not [var prPath, var filesPath, var outPath])
        {
            return UsageError("pr-context.cs <pr.json> <files.json> <out.json>");
        }

        Json.WriteFile(outPath, PrContext.BuildContext(Json.ParseFile(prPath), Json.ParseFile(filesPath).Items()));
        return Success;
    }
}
