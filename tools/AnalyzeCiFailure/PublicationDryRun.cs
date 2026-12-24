// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Intercepts every GitHub write of a <c>publish --dry-run</c> invocation at the HTTP transport, records it, and
/// answers it with a synthetic success so publication runs to completion against current GitHub state.
/// </summary>
/// <remarks>
/// Interception sits below every analyzer client (including the check-run client created with
/// <see cref="Aspire.TestTools.GitHubApiClient.WithToken"/>), so no publication code path can bypass it. GET and HEAD
/// requests still reach GitHub because the preview must reflect current issues, comments and runs. Synthetic
/// responses carry only the fields the publisher validates: created issues and comments get IDs and numbers from
/// <see cref="FirstSyntheticId"/> upward, with canonical-looking URLs so validation accepts them. Those values then
/// appear in rendered cross-links and in the local history commit; they never name a real GitHub object.
/// </remarks>
internal sealed partial class PublicationDryRun : DelegatingHandler
{
    /// <summary>First synthetic issue number and ID; far above any real microsoft/aspire issue number.</summary>
    internal const long FirstSyntheticId = 999_999_001;

    private readonly List<JsonObject> _effects = [];
    private long _nextId = FirstSyntheticId;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        var body = request.Content is { } content
            ? JsonNode.Parse(await content.ReadAsStringAsync(cancellationToken))
            : null;
        var effect = new JsonObject
        {
            ["method"] = request.Method.Method,
            ["path"] = path,
            ["body"] = body?.DeepClone(),
            ["status"] = null,
            ["response"] = null,
        };
        lock (_effects)
        {
            _effects.Add(effect);
        }

        HttpStatusCode status;
        JsonNode? response;
        try
        {
            (status, response) = request.Method == HttpMethod.Patch
                ? await PreviewPatchAsync(request, body, cancellationToken)
                : Synthesize(request.Method, path, body);
        }
        catch
        {
            if (request.Method == HttpMethod.Patch)
            {
                lock (_effects)
                {
                    effect["previewFailed"] = true;
                }
            }

            throw;
        }
        lock (_effects)
        {
            effect["status"] = (int)status;
            effect["response"] = response?.DeepClone();
        }

        return new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(response?.ToJsonString() ?? "", Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>Writes the ordered intercepted requests and a Markdown preview of them.</summary>
    internal async Task WriteAsync(string directory, CancellationToken cancellationToken)
    {
        JsonObject[] effects;
        lock (_effects)
        {
            effects = [.. _effects.Select(effect => (JsonObject)effect.DeepClone())];
        }
        Directory.CreateDirectory(directory);
        Write(Path.Combine(directory, "effects.json"), new JsonArray(effects));
        await File.WriteAllTextAsync(Path.Combine(directory, "summary.md"), RenderSummary(effects), cancellationToken);
    }

    /// <summary>Writes the writes intercepted before a failure, so a failed preview still shows how far it got.</summary>
    internal async Task WriteBestEffortAsync(string directory)
    {
        try
        {
            await WriteAsync(directory, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AnalysisCommandContext.Error.WriteLine($"::warning::Unable to write the dry-run preview: {Display(error.Message)}");
        }
    }

    /// <summary>
    /// Answers an edit with the current resource, read from GitHub, overlaid with the requested fields.
    /// </summary>
    /// <remarks>
    /// Edit callers validate the returned resource, for example a PR comment's <c>html_url</c> must name its PR, which
    /// only GitHub knows. A failed read is returned as the edit's failure, as a real edit of that resource would fail.
    /// </remarks>
    private async Task<(HttpStatusCode, JsonNode?)> PreviewPatchAsync(HttpRequestMessage request, JsonNode? body, CancellationToken cancellationToken)
    {
        using var read = new HttpRequestMessage(HttpMethod.Get, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
        foreach (var header in request.Headers)
        {
            read.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        using var current = await base.SendAsync(read, cancellationToken);
        var text = await current.Content.ReadAsStringAsync(cancellationToken);
        if (current.StatusCode != HttpStatusCode.OK || JsonNode.Parse(text) is not JsonObject resource)
        {
            return (current.StatusCode == HttpStatusCode.OK ? HttpStatusCode.BadGateway : current.StatusCode, null);
        }
        if (body is JsonObject fields)
        {
            foreach (var (name, value) in fields)
            {
                resource[name] = value?.DeepClone();
            }
        }

        return (HttpStatusCode.OK, resource);
    }

    private (HttpStatusCode, JsonNode?) Synthesize(HttpMethod method, string path, JsonNode? body)
    {
        var repository = RepositoryPathRegex().Match(path) is { Success: true } match ? match.Groups["repo"].Value : null;
        var issueComments = IssueCommentsPathRegex().Match(path);
        if (method == HttpMethod.Post && repository is not null && path == $"repos/{repository}/issues")
        {
            var number = NextId();
            return (HttpStatusCode.Created, new JsonObject
            {
                ["id"] = number,
                ["number"] = number,
                ["html_url"] = $"https://github.com/{repository}/issues/{number}",
                ["state"] = "open",
            });
        }
        if (method == HttpMethod.Post && issueComments.Success)
        {
            var id = NextId();
            return (HttpStatusCode.Created, new JsonObject
            {
                ["id"] = id,
                ["html_url"] = $"https://github.com/{issueComments.Groups["repo"].Value}/issues/{issueComments.Groups["number"].Value}#issuecomment-{id}",
            });
        }
        if (method == HttpMethod.Post && IssueLabelsPathRegex().IsMatch(path))
        {
            // Adding labels to an issue answers 200 with the issue's labels rather than 201.
            // https://docs.github.com/en/rest/issues/labels#add-labels-to-an-issue
            var labels = (body?["labels"] as JsonArray ?? []).Select(label => (JsonNode)new JsonObject { ["name"] = label?.DeepClone() });
            return (HttpStatusCode.OK, new JsonArray([.. labels]));
        }
        if (method == HttpMethod.Post && repository is not null && path == $"repos/{repository}/check-runs")
        {
            var id = NextId();
            return (HttpStatusCode.Created, new JsonObject { ["id"] = id, ["html_url"] = $"https://github.com/{repository}/runs/{id}" });
        }

        return method == HttpMethod.Post ? (HttpStatusCode.Created, new JsonObject())
            : method == HttpMethod.Delete ? (HttpStatusCode.NoContent, null)
            : (HttpStatusCode.OK, new JsonObject());
    }

    private long NextId() => Interlocked.Increment(ref _nextId) - 1;

    private static string RenderSummary(IReadOnlyList<JsonObject> effects)
    {
        var builder = new StringBuilder();
        builder.Append("# CI failure publication dry run\n\n");
        builder.Append("Nothing below was sent to GitHub, and the history branch was not pushed. ");
        builder.Append(CultureInfo.InvariantCulture, $"Issue numbers, comment IDs and check run IDs from {FirstSyntheticId} upward are synthetic placeholders, ");
        builder.Append("including where they appear in rendered bodies and links.\n");
        if (effects.Count == 0)
        {
            builder.Append("\nPublication would make no GitHub writes.\n");
            return builder.ToString();
        }

        var issues = new StringBuilder();
        var comments = new StringBuilder();
        var other = new StringBuilder();
        var issueLabels = effects
            .Where(effect => Text(effect["method"]) == "POST" && IssueLabelsPathRegex().IsMatch(Text(effect["path"])!))
            .GroupBy(effect => IssueLabelsPathRegex().Match(Text(effect["path"])!).Groups["number"].Value)
            .ToDictionary(group => group.Key, group => group.SelectMany(effect => Labels(effect["body"])).Distinct(StringComparer.Ordinal).ToArray());
        var renderedIssueUpdates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var effect in effects)
        {
            var method = Text(effect["method"])!;
            var path = Text(effect["path"])!;
            var body = effect["body"];
            var response = effect["response"];
            if (method == "POST" && RepositoryPathRegex().Match(path) is { Success: true } repository && path == $"repos/{repository.Groups["repo"].Value}/issues")
            {
                issues.Append(CultureInfo.InvariantCulture, $"\n### Create issue #{GetValueText(response?["number"])}: {Text(body?["title"])}\n\n");
                issues.Append(CultureInfo.InvariantCulture, $"- Labels: {FormatLabels(Labels(body))}\n");
                AppendBody(issues, Text(body?["body"]));
            }
            else if (method == "PATCH" && IssuePathRegex().Match(path) is { Success: true } issue)
            {
                // One issue can get several edits, such as a body update and a reopen; preview their combined result.
                var number = issue.Groups["number"].Value;
                if (!renderedIssueUpdates.Add(number))
                {
                    continue;
                }
                var edits = effects.Where(e => Text(e["method"]) == "PATCH" && Text(e["path"]) == path).ToArray();
                var changes = new JsonObject();
                foreach (var (name, value) in edits.SelectMany(e => e["body"] as JsonObject ?? []))
                {
                    changes[name] = value?.DeepClone();
                }
                var added = issueLabels.GetValueOrDefault(number) ?? [];
                var existing = (edits[^1]["response"]?["labels"] as JsonArray ?? []).Select(label => Text(label?["name"]) ?? "");
                var title = Text(changes["title"]) ?? Text(edits[^1]["response"]?["title"]);
                issues.Append(CultureInfo.InvariantCulture, $"\n### Update issue #{number}{(title is null ? "" : ": " + title)}\n\n");
                issues.Append(CultureInfo.InvariantCulture, $"- Changes: {string.Join(", ", changes.Select(field => field.Key == "state" ? $"state → {Text(field.Value)}" : field.Key))}\n");
                issues.Append(CultureInfo.InvariantCulture, $"- Labels: {FormatLabels(existing.Concat(added).Distinct(StringComparer.Ordinal))}");
                issues.Append(added.Length == 0 ? "\n" : $" (adds {FormatLabels(added)})\n");
                AppendBody(issues, changes.ContainsKey("body") ? Text(changes["body"]) : Text(edits[^1]["response"]?["body"]));
            }
            else if (method == "POST" && IssueLabelsPathRegex().IsMatch(path))
            {
                // Listed with the issue update above; an issue only gets labels added when it is updated.
                if (!effects.Any(e => Text(e["method"]) == "PATCH" && IssuePathRegex().Match(Text(e["path"])!) is { Success: true } m &&
                    m.Groups["number"].Value == IssueLabelsPathRegex().Match(path).Groups["number"].Value))
                {
                    issues.Append(CultureInfo.InvariantCulture, $"\n### Add labels to issue #{IssueLabelsPathRegex().Match(path).Groups["number"].Value}\n\n- Labels: {FormatLabels(Labels(body))}\n");
                }
            }
            else if (method == "POST" && IssueCommentsPathRegex().Match(path) is { Success: true } target)
            {
                comments.Append(CultureInfo.InvariantCulture, $"\n### Create comment on #{target.Groups["number"].Value}\n\n");
                AppendBody(comments, Text(body?["body"]));
            }
            else if (method == "PATCH" && CommentPathRegex().Match(path) is { Success: true } comment)
            {
                comments.Append(CultureInfo.InvariantCulture, $"\n### Update comment {comment.Groups["id"].Value} ({Text(response?["html_url"])})\n\n");
                AppendBody(comments, Text(body?["body"]));
            }
            else if (method == "POST" && path.EndsWith("/rerun-failed-jobs", StringComparison.Ordinal))
            {
                other.Append(CultureInfo.InvariantCulture, $"\n### Rerun failed jobs\n\n- {MarkdownFormatting.CodeSpan($"{method} {path}")}\n");
            }
            else if (method == "POST" && path.EndsWith("/check-runs", StringComparison.Ordinal))
            {
                other.Append(CultureInfo.InvariantCulture, $"\n### Check run: {Text(body?["name"])}\n\n");
                other.Append(CultureInfo.InvariantCulture, $"- Commit: {MarkdownFormatting.CodeSpan(Text(body?["head_sha"]) ?? "")}\n- Title: {Text(body?["output"]?["title"])}\n");
                AppendBody(other, Text(body?["output"]?["summary"]));
            }
            else
            {
                other.Append(CultureInfo.InvariantCulture, $"\n### {MarkdownFormatting.CodeSpan($"{method} {path}")}\n");
                AppendBody(other, body?.ToJsonString(), "json");
            }
        }
        AppendSection(builder, "Issues", issues);
        AppendSection(builder, "Comments", comments);
        AppendSection(builder, "Other writes", other);

        return builder.ToString();
    }

    private static void AppendSection(StringBuilder builder, string heading, StringBuilder content)
    {
        if (content.Length > 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $"\n## {heading}\n").Append(content);
        }
    }

    /// <summary>Appends text verbatim inside a fence longer than any backtick run it contains.</summary>
    private static void AppendBody(StringBuilder builder, string? text, string language = "markdown")
    {
        if (text is null)
        {
            return;
        }
        var fence = new string('`', Math.Max(3, BacktickRunRegex().Matches(text).Select(m => m.Length + 1).DefaultIfEmpty(0).Max()));
        if (builder.Length < 2 || builder[^1] != '\n' || builder[^2] != '\n')
        {
            builder.Append('\n');
        }
        builder.Append(CultureInfo.InvariantCulture, $"{fence}{language}\n{text.ReplaceLineEndings("\n").TrimEnd('\n')}\n{fence}\n");
    }

    private static IEnumerable<string> Labels(JsonNode? body)
        => (body?["labels"] as JsonArray ?? []).Select(label => Text(label) ?? "");

    private static string FormatLabels(IEnumerable<string> labels)
        => labels.Any() ? string.Join(", ", labels.Select(MarkdownFormatting.CodeSpan)) : "none";

    [GeneratedRegex(@"^repos/(?<repo>[^/]+/[^/]+)/")]
    private static partial Regex RepositoryPathRegex();

    [GeneratedRegex(@"^repos/(?<repo>[^/]+/[^/]+)/issues/(?<number>[0-9]+)\z")]
    private static partial Regex IssuePathRegex();

    [GeneratedRegex(@"^repos/(?<repo>[^/]+/[^/]+)/issues/(?<number>[0-9]+)/labels\z")]
    private static partial Regex IssueLabelsPathRegex();

    [GeneratedRegex(@"^repos/(?<repo>[^/]+/[^/]+)/issues/(?<number>[0-9]+)/comments\z")]
    private static partial Regex IssueCommentsPathRegex();

    [GeneratedRegex(@"^repos/(?<repo>[^/]+/[^/]+)/issues/comments/(?<id>[0-9]+)\z")]
    private static partial Regex CommentPathRegex();

    [GeneratedRegex("`+")]
    private static partial Regex BacktickRunRegex();
}
