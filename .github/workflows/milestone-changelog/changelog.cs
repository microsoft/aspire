#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:include ../../../tools/Aspire.TestTools/ProcessRunner.cs
#:include ChangelogPage.cs

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.TestTools;

try
{
    if (args is not ([ "fetch", _ ] or [ "publish", _, _ ]))
    {
        throw new ArgumentException("Usage: changelog.cs fetch <artifact-directory> | publish <milestone-memory-directory> <fetch-data-directory>");
    }

    var milestone = RequiredEnvironment("MILESTONE");
    if (!Regex.IsMatch(milestone, @"\A[0-9]+(?:\.[0-9]+)+\z"))
    {
        throw new ArgumentException("MILESTONE must be a dotted numeric version.");
    }

    var changelog = new MilestoneChangelog(RequiredEnvironment("GITHUB_REPOSITORY"), milestone);
    if (args[0] == "fetch")
    {
        var docsStart = RequiredEnvironment("MILESTONE_START");
        if (!DateOnly.TryParseExact(docsStart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !int.TryParse(RequiredEnvironment("BATCH_SIZE"), NumberStyles.None, CultureInfo.InvariantCulture, out var batchSize) ||
            batchSize <= 0)
        {
            throw new ArgumentException("Expected MILESTONE_START in yyyy-MM-dd format and a positive BATCH_SIZE.");
        }

        var hasWork = await changelog.FetchAsync(args[1], RequiredEnvironment("DOCS_REPO"), docsStart, batchSize);
        File.AppendAllText(RequiredEnvironment("GITHUB_OUTPUT"), $"has_work={(hasWork ? "true" : "false")}\n");
    }
    else
    {
        _ = RequiredEnvironment("GH_AW_AGENT_OUTPUT");
        await changelog.PublishAsync(args[1], args[2], RequiredEnvironment("DOCS_REPO"), RequiredEnvironment("RELEASE_NOTES_URL"),
            Environment.GetEnvironmentVariable("GITHUB_RUN_ID") ?? "unknown");
    }

    return 0;
}
catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
{
    MilestoneChangelog.Annotate("error", error.Message);
    return 1;
}

static string RequiredEnvironment(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"{name} is required.");

internal sealed class MilestoneChangelog(string repository, string milestone)
{
    private const string MemoryBranch = "memory/milestone-changelog";
    private const string PullRequestFields = "number,title,body,author,mergedBy,mergedAt,labels,additions,deletions,changedFiles";
    private readonly string _pageName = $"{milestone}-Change-log";
    private readonly string _feedbackTitle = $"[{milestone}] Changelog feedback";

    public async Task<bool> FetchAsync(string artifactRoot, string docsRepository, string docsStart, int batchSize)
    {
        var data = Directory.CreateDirectory(Path.Combine(artifactRoot, "pr-data")).FullName;
        var memory = Path.Combine(data, "memory", milestone);
        var scratch = Directory.CreateTempSubdirectory("milestone-changelog-");
        try
        {
            var memoryRepo = Path.Combine(scratch.FullName, "memory");
            if (await CloneAsync(memoryRepo, RepoUrl(), MemoryBranch))
            {
                var existing = Path.Combine(memoryRepo, milestone);
                if (Directory.Exists(existing))
                {
                    CopyDirectory(existing, memory);
                    CopyDirectory(existing, Path.Combine(artifactRoot, "agent", "memory", milestone));
                }
            }

            var prs = await ListPullRequestsAsync(repository, $"milestone:{milestone}", PullRequestFields);
            WriteJson(Path.Combine(data, "all-milestone-prs.json"), prs);
            var batch = Unprocessed(prs, Path.Combine(memory, "prs"), batchSize);
            foreach (var pr in batch)
            {
                await EnrichAsync(pr);
            }
            WriteJson(Path.Combine(data, "batch-prs.json"), batch);

            // A full product batch means more product PRs could be pending; don't advance docs past it.
            var docsRange = batch.Length == batchSize
                ? $"merged:{docsStart}..{batch[^1]["mergedAt"]!.GetValue<string>()}"
                : $"merged:>={docsStart}";
            var docs = await ListPullRequestsAsync(docsRepository, docsRange, $"{PullRequestFields},files");
            WriteJson(Path.Combine(data, "all-docs-prs.json"), docs);
            var docsBatch = Unprocessed(docs, Path.Combine(memory, "prs-docs"), batchSize);
            WriteJson(Path.Combine(data, "batch-docs-prs.json"), docsBatch);

            Console.WriteLine($"Product PRs: {batch.Length} pending in this batch / {prs.Length} total. Docs PRs: {docsBatch.Length} / {docs.Length}.");
            return batch.Length != 0 || docsBatch.Length != 0;
        }
        finally
        {
            DeleteScratch(scratch);
        }
    }

    public async Task PublishAsync(string sourceMemory, string dataDirectory, string docsRepository, string releaseNotesUrl, string runId)
    {
        if (!Directory.Exists(sourceMemory))
        {
            throw new InvalidOperationException($"Changelog memory is missing: {sourceMemory}");
        }
        NormalizeJsonFiles(sourceMemory);

        // The page links to the feedback issue, so it must exist before rendering.
        var feedbackIssue = await FindFeedbackIssueAsync() ?? await CreateFeedbackIssueAsync();
        var loaded = ChangelogPage.Load(sourceMemory, Path.Combine(dataDirectory, "pr-data"), warning => Annotate("warning", warning));
        var body = ChangelogPage.Render(new ChangelogPageData(
            repository, docsRepository, milestone, releaseNotesUrl, feedbackIssue, loaded.Entries, loaded.Prs, loaded.DocsPrs, loaded.AnalyzedThrough));

        // Skipped files aren't committed. A PR whose entry was rejected then gets no new tracker on the memory
        // branch, so the next run processes it again. Copies already on the branch are left as they were,
        // because CopyDirectory only adds and overwrites files.
        foreach (var file in loaded.SkippedFiles)
        {
            File.Delete(file);
        }

        var scratch = Directory.CreateTempSubdirectory("milestone-changelog-");
        try
        {
            var wiki = Path.Combine(scratch.FullName, "wiki");
            if (!await CloneAsync(wiki, RepoUrl(wiki: true)))
            {
                await InitializeAsync(wiki, RepoUrl(wiki: true));
            }
            File.WriteAllText(Path.Combine(wiki, $"{_pageName}.md"), body);
            var home = Path.Combine(wiki, "Home.md");
            var original = File.Exists(home) ? File.ReadAllText(home) : null;
            var updated = UpdateWikiHome(original, $"- [{milestone} Change log]({_pageName})");
            if (updated != original)
            {
                File.WriteAllText(home, updated);
            }
            await CommitAndPushAsync(wiki, $"Update {_pageName}", ["add", "--", $"{_pageName}.md", "Home.md"], ["push"]);

            var memory = Path.Combine(scratch.FullName, "memory");
            if (!await CloneAsync(memory, RepoUrl(), MemoryBranch))
            {
                await InitializeAsync(memory, RepoUrl(), MemoryBranch);
            }
            CopyDirectory(sourceMemory, Path.Combine(memory, milestone));
            await CommitAndPushAsync(memory, $"Update repo memory from workflow run {runId}", ["add", "-A"], ["push", "origin", $"HEAD:{MemoryBranch}"]);
        }
        finally
        {
            DeleteScratch(scratch);
        }
    }

    private async Task<long> CreateFeedbackIssueAsync()
    {
        var url = $"https://github.com/{repository}/wiki/{_pageName}";
        var created = await GhOutputAsync(["issue", "create", "--repo", repository, "--title", _feedbackTitle, "--label", "changelog", "--body",
            $"Post comments on this issue to provide editorial feedback for the [{_pageName} wiki page]({url}).\n\nExamples: \"Exclude PR #1234\", \"Rename: X \u2192 Y\", \"Merge PRs #1234 and #5678\"."]);
        Console.WriteLine($"Created feedback issue: {_feedbackTitle}");

        // gh issue create prints the new issue URL, e.g. https://github.com/microsoft/aspire/issues/22650
        var match = Regex.Match(created, @"/issues/([0-9]+)\s*\z");
        return match.Success
            ? long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : throw new InvalidOperationException($"Could not read the created feedback issue number from: {created}");
    }

    private static void NormalizeJsonFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
        {
            string normalized;
            var text = File.ReadAllText(file);
            try
            {
                normalized = ChangelogPage.NormalizeJson(text);
            }
            catch (JsonException error)
            {
                Annotate("warning", $"Leaving invalid JSON file unformatted: {Path.GetRelativePath(directory, file)}: {error.Message}");
                continue;
            }
            if (normalized != text)
            {
                File.WriteAllText(file, normalized);
            }
        }
    }

    internal static string UpdateWikiHome(string? original, string link)
    {
        if (original is null)
        {
            return $"Welcome to the aspire wiki!\n\n## Change logs\n\n{link}\n";
        }

        var lines = original.ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines.Contains(link, StringComparer.Ordinal))
        {
            return original;
        }

        if (lines is [.., ""])
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var heading = lines.IndexOf("## Change logs");
        if (heading >= 0)
        {
            var offset = heading + 1;
            while (offset < lines.Count && string.IsNullOrWhiteSpace(lines[offset]))
            {
                lines.RemoveAt(offset);
            }
            lines.InsertRange(offset, ["", link]);
        }
        else
        {
            lines.AddRange(["", "## Change logs", "", link]);
        }

        return $"{string.Join('\n', lines)}\n";
    }

    private static async Task<JsonObject[]> ListPullRequestsAsync(string repo, string search, string fields)
    {
        TimeSpan[] delays = [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
        for (var attempt = 0; ; attempt++)
        {
            var result = await RunGhAsync(["pr", "list", "--repo", repo, "--state", "merged", "--limit", "5000", "--search", search, "--json", fields]);
            if (result.ExitCode == 0)
            {
                JsonNode? value;
                try
                {
                    value = JsonNode.Parse(result.Output);
                }
                catch (JsonException error) when (attempt < delays.Length)
                {
                    Annotate("warning", $"gh pr list returned invalid JSON for {repo}; retrying in {delays[attempt].TotalSeconds}s: {error.Message}");
                    await Task.Delay(delays[attempt]);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    Annotate("warning", result.Error);
                }
                return ReadRows(value).OrderBy(pr => pr["mergedAt"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
            }

            if (attempt >= delays.Length || !Regex.IsMatch(result.Error, @"HTTP 5[0-9][0-9]|unexpected end of JSON input"))
            {
                throw new InvalidOperationException($"gh pr list failed for {repo}: {result.Error}");
            }

            Annotate("warning", $"gh pr list failed for {repo}; retrying in {delays[attempt].TotalSeconds}s: {result.Error}");
            await Task.Delay(delays[attempt]);
        }
    }

    private async Task EnrichAsync(JsonObject pr)
    {
        var number = pr["number"]!.GetValue<long>();
        var view = await RunGhAsync(["pr", "view", number.ToString(CultureInfo.InvariantCulture), "--repo", repository, "--json", "files,comments"]);
        if (view.ExitCode != 0)
        {
            Annotate("warning", $"Could not enrich PR #{number} with files and comments: {view.Error}");
        }

        var details = view.ExitCode == 0 ? JsonNode.Parse(view.Output) : null;
        pr["files"] = ProjectRows(details?["files"], file => new JsonObject
        {
            ["path"] = file["path"]?.DeepClone(),
            ["additions"] = file["additions"]?.DeepClone(),
            ["deletions"] = file["deletions"]?.DeepClone(),
            ["changeType"] = file["changeType"]?.DeepClone()
        });
        pr["comments"] = ProjectRows(details?["comments"], comment => new JsonObject
        {
            ["author"] = comment["author"]?["login"]?.DeepClone(),
            ["body"] = comment["body"]?.DeepClone(),
            ["createdAt"] = comment["createdAt"]?.DeepClone()
        });

        // The workflow token sees collaborator permissions more reliably than authorAssociation.
        var association = "UNKNOWN";
        if (pr["author"]?["login"]?.GetValue<string>() is { Length: > 0 } login)
        {
            var lookup = await RunGhAsync(["api", $"repos/{repository}/collaborators/{login}/permission", "--jq", ".permission"]);
            if (lookup.ExitCode != 0)
            {
                Annotate("warning", $"Could not read the author's repository permissions for PR #{number}: {lookup.Error}");
            }
            association = lookup.ExitCode == 0 && lookup.Output.Trim() is ("write" or "maintain" or "admin") ? "MEMBER" : "CONTRIBUTOR";
        }
        pr["authorAssociation"] = association;
    }

    internal static JsonObject[] Unprocessed(IEnumerable<JsonObject> merged, string trackingDirectory, int batchSize)
    {
        // Tracker files are named yyyyMMddTHHmm-<PR number>.json; their presence means processed.
        var processed = new HashSet<long>();
        if (Directory.Exists(trackingDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(trackingDirectory, "*.json"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var separator = stem.LastIndexOf('-');
                if (separator >= 0 && long.TryParse(stem.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                {
                    processed.Add(number);
                }
            }
        }
        return merged.Where(pr => !processed.Contains(pr["number"]!.GetValue<long>())).Take(batchSize).ToArray();
    }

    private async Task<long?> FindFeedbackIssueAsync()
    {
        var json = await GhOutputAsync(["issue", "list", "--repo", repository, "--state", "open", "--limit", "5",
            "--search", $"in:title \"{_feedbackTitle}\"", "--json", "number,title"]);
        return SelectFeedbackIssue(JsonNode.Parse(json), _feedbackTitle, warning => Annotate("warning", warning));
    }

    internal static long? SelectFeedbackIssue(JsonNode? issues, string title, Action<string> warn)
    {
        // The search is fuzzy, so keep only exact title matches. If someone opened a duplicate, use the
        // oldest issue so the page keeps linking to the same one rather than failing publication.
        var matches = ReadRows(issues)
            .Where(issue => issue["title"]?.GetValue<string>() == title)
            .Select(issue => issue["number"]!.GetValue<long>())
            .Order()
            .ToArray();
        if (matches.Length > 1)
        {
            warn($"More than one open issue has the exact title '{title}': {string.Join(", ", matches.Select(n => n.ToString(CultureInfo.InvariantCulture)))}. Using #{matches[0].ToString(CultureInfo.InvariantCulture)}.");
        }
        return matches.Length == 0 ? null : matches[0];
    }

    private static JsonObject[] ReadRows(JsonNode? value) =>
        value is JsonArray array && array.All(row => row is JsonObject)
            ? array.Cast<JsonObject>().ToArray()
            : throw new JsonException("Expected a JSON array of objects.");

    private static JsonArray ProjectRows(JsonNode? value, Func<JsonObject, JsonObject> project) =>
        value is null ? [] : new JsonArray(ReadRows(value).Select(project).ToArray());

    private static void WriteJson<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value));

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void DeleteScratch(DirectoryInfo scratch)
    {
        if (OperatingSystem.IsWindows())
        {
            // Git marks cloned pack files read-only, which prevents recursive deletion on Windows.
            foreach (var file in scratch.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        scratch.Delete(recursive: true);
    }

    private string RepoUrl(bool wiki = false) => $"https://github.com/{repository}{(wiki ? ".wiki" : "")}.git";

    private static async Task<bool> CloneAsync(string destination, string url, string? branch = null)
    {
        var result = await RunGitAsync(
            Environment.CurrentDirectory,
            branch is null ? ["clone", "--depth", "1", url, destination] : ["clone", "--depth", "1", "--branch", branch, url, destination]);
        if (result.ExitCode == 0)
        {
            return true;
        }
        if (branch is null
            ? result.Error.Contains("Repository not found.", StringComparison.OrdinalIgnoreCase)
            : result.Error.Contains($"Remote branch {branch} not found", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        throw new InvalidOperationException($"Could not clone {url}: {result.Error}");
    }

    private static async Task InitializeAsync(string directory, string url, string? branch = null)
    {
        Directory.CreateDirectory(directory);
        await CheckGitAsync(directory, ["init"]);
        if (branch is not null)
        {
            await CheckGitAsync(directory, ["checkout", "--orphan", branch]);
        }
        else
        {
            await CheckGitAsync(directory, ["config", "push.default", "current"]);
        }
        await CheckGitAsync(directory, ["remote", "add", "origin", url]);
    }

    private static async Task CommitAndPushAsync(string directory, string message, string[] stage, string[] push)
    {
        await CheckGitAsync(directory, stage);
        var diff = await RunGitAsync(directory, ["diff", "--cached", "--quiet"]);
        if (diff.ExitCode == 0)
        {
            Console.WriteLine($"No changes: {message}");
            return;
        }
        if (diff.ExitCode != 1)
        {
            throw new InvalidOperationException($"Could not compare staged changes: {diff.Error}");
        }
        await CheckGitAsync(directory, ["-c", "user.name=github-actions[bot]", "-c", "user.email=github-actions[bot]@users.noreply.github.com", "commit", "-m", message]);
        await CheckGitAsync(directory, push);
    }

    private static async Task CheckGitAsync(string directory, string[] args)
    {
        var result = await RunGitAsync(directory, args);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git failed: {result.Error}");
        }
    }

    private static Task<ProcessResult> RunGitAsync(string directory, string[] args) =>
        ProcessRunner.RunAsync("git", ["-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential", .. args], directory,
            new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" });

    private static Task<ProcessResult> RunGhAsync(string[] args) => ProcessRunner.RunAsync("gh", args, Environment.CurrentDirectory);

    private static async Task<string> GhOutputAsync(string[] args)
    {
        var result = await RunGhAsync(args);
        return result.ExitCode == 0 ? result.Output : throw new InvalidOperationException($"gh failed: {result.Error}");
    }

    internal static void Annotate(string level, string text)
    {
        if (Environment.GetEnvironmentVariable("GH_TOKEN") is { Length: > 0 } token)
        {
            text = text.Replace(token, "***", StringComparison.Ordinal);
        }
        // Workflow command text uses percent escaping, and legacy ##[ markers must stay inert.
        var safeText = text.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal)
            .Replace("\n", "%0A", StringComparison.Ordinal)
            .Replace("##[", "##\\[", StringComparison.Ordinal);
        Console.Error.WriteLine($"::{level}::{safeText}");
    }
}
