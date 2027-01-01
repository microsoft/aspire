// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json.Nodes;
using Infrastructure.Tests.TestServices;
using Xunit;

namespace Infrastructure.Tests;

public abstract partial class AnalyzeCiFailureScenario
{
    protected CommandResult? _publicationHistoryBefore;
    private PublicationGitHubFixture? _publicationFixture;

    protected IReadOnlyCollection<string> PublicationCalls => _publicationFixture!.Handler.Requests;
    protected IReadOnlyCollection<JsonObject> PublicationMutations => _publicationFixture!.Mutations;

    protected JsonObject? FindIssuePatch(string property, string value)
        => PublicationMutations.SingleOrDefault(request => request["method"]!.GetValue<string>() == "PATCH" &&
            request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues/77" &&
            request["body"]?[property]?.GetValue<string>() == value);

    /// <summary>Gets or sets the check run token passed to publication commands. Empty means none.</summary>
    protected string PublicationChecksToken { get; set; } = "";

    protected Aspire.TestTools.GitHubApiClient CreatePublicationGitHubClient(bool failIssueCreation = false)
    {
        var ownsHandler = _publicationFixture is null;
        _publicationFixture ??= new PublicationGitHubFixture(_workspace.Path, failIssueCreation);
        return CreateGitHubClient(_publicationFixture.Handler, disposeHandler: ownsHandler);
    }

    protected async Task WriteGroupedFixtureAsync(bool pullRequest = false)
    {
        var scope = pullRequest
            ? "\"run_scope\":\"pull-request\",\"pr\":{\"number\":42}"
            : "\"run_scope\":\"main\",\"pr\":null";
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,{{scope}},"verdict":"flaky-test","failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Method(value: 1/2)","job":"Tests","job_id":123,"error":"untrusted","classification":"flaky","reason":"Timeout"},{"name":"Tests.Other","job":"Tests","job_id":123,"error":"untrusted","classification":"flaky","reason":"Timeout"}],"causes":["debugger-timeout"]}""",
            pullRequest
                ? """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42","head_sha":"pr-head"}"""
                : """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":123,"name":"Tests"}]""",
            "debugger-timeout.json",
            """{"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","error_pattern":"Connection timed out","job_ids":[123],"tests":[{"name":"Tests.Method(value: 1/2)","job_id":123},{"name":"Tests.Other","job_id":123}]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Method(value: 1/2)","job":"Tests","job_id":123,"result_file":"results.trx","result_format":"trx","error":"Trusted debugger timeout"},{"test":"Tests.Other","job":"Tests","job_id":123,"result_file":"results.trx","result_format":"trx","error":"Trusted debugger timeout"}]""");
        await WriteTrustedPublicationContextAsync();
    }

    /// <summary>Writes a grouped fixture with a second cause whose issue creation fails after the first succeeds.</summary>
    protected async Task WriteLaterIssueFailureFixtureAsync()
    {
        await WriteGroupedFixtureAsync();
        var analysisDirectory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(analysisDirectory, "causes", "debugger-timeout.json")))!;
        cause["id"] = "second-timeout";
        cause["title"] = "Second timeout";
        await File.WriteAllTextAsync(Path.Combine(analysisDirectory, "causes", "second-timeout.json"), cause.ToJsonString());
        var summaryPath = Path.Combine(analysisDirectory, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["causes"]!.AsArray().Add("second-timeout");
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-second-issue"), "");
    }

    /// <summary>
    /// Writes a main run attempt whose only failure is a transient infrastructure cause, and makes the live run and the
    /// main ref report that attempt as the latest failure of main's head commit.
    /// </summary>
    protected async Task WriteMainInfrastructureFixtureAsync(int attempt)
    {
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,"run_attempt":{{attempt}},"run_scope":"main","verdict":"transient-infra","pr":null,"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            $$"""{"run_id":123,"run_attempt":{{attempt}},"run_scope":"main","pr_numbers":"","head_sha":"main-head"}""",
            """[{"id":123,"name":"Build"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"timed out","job_ids":[123]}""");
        await WriteTrustedPublicationContextAsync();
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "main-run-attempt"), attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task WriteTrustedPublicationContextAsync()
    {
        foreach (var name in new[] { "pr-metadata.json", "triggering-merge-pr.json", "last-successful-main-run.json", "candidate-merge-history-status.json" })
        {
            await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, name), "{}");
        }
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/candidate-merges.json"), "[]");
    }

    protected static JsonObject CreateTrustedOccurrence(string scope, string prNumbers, string job)
    {
        var id = AnalyzeCiFailure.NormalizedJsonNumber.Parse("1");
        var cause = new AnalyzeCiFailure.FailureCause("cause", "cause.json", AnalyzeCiFailure.CauseType.InfrastructureFailure, [id], default);
        var bundle = AnalyzeCiFailureFixtures.CreateEvidence(
            AnalyzeCiFailure.CiFailureJson.ReadEnum<AnalyzeCiFailure.RunScope>(scope, "Invalid test scope"));
        var analysis = new AnalyzeCiFailure.ValidatedAnalysis(
            new AnalyzeCiFailure.AnalysisReport(),
            new AnalyzeCiFailure.ValidatedRun(
                AnalyzeCiFailure.CiFailureJson.ReadEnum<AnalyzeCiFailure.RunScope>(scope, "Invalid test scope"),
                "https://github.com/microsoft/aspire/actions/runs/123",
                prNumbers),
            [new AnalyzeCiFailure.FailedJob(id, "1", job)],
            [cause],
            [],
            new AnalyzeCiFailure.RunEvidence(new(), new(), []))
        {
            Bundle = bundle,
            CapturedPublication = AnalyzeCiFailure.PublicationEvidence.FromBundle(bundle),
        };

        return AnalyzeCiFailure.AnalysisPublisher.CreateOccurrence(analysis, cause, JsonValue.Create(value: 123)!, "2026-08-31T12:00:00Z");
    }

    protected async Task<CommandResult> RunSuccessfulGroupedPublicationAsync(
        JsonObject? history = null,
        string? body = null,
        string state = "open",
        bool useTypedProposal = false,
        string? pullRequestMode = null,
        string? adoptIssue = null)
    {
        await InitializePublicationRemoteAsync(history);
        if (body is not null)
        {
            await File.WriteAllTextAsync(
                Path.Combine(_workspace.Path, "issue.json"),
                new JsonArray(new JsonObject
                {
                    ["number"] = 77,
                    ["state"] = state,
                    ["body"] = body,
                    ["html_url"] = "https://github.com/microsoft/aspire/issues/77",
                    ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
                }).ToJsonString());
        }
        if (adoptIssue is not null)
        {
            AnalyzeCiFailureFixtures.Write(_workspace.Path);
            return await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z", pullRequestMode, adoptIssue);
        }

        return useTypedProposal
            ? await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z", pullRequestMode)
            : await RunPublicationCommandAsync("2026-10-21T01:00:00Z", pullRequestMode);
    }

    protected async Task InitializePublicationRemoteAsync(JsonObject? history)
    {
        var result = await RunProcessAsync("git", ["--no-pager", "init", "--bare", "remote.git"]);
        Assert.True(result.ExitCode == 0, result.Output);
        var seedMalformedHistory = File.Exists(Path.Combine(_workspace.Path, "seed-unselected-malformed"));
        if (history is null && !seedMalformedHistory)
        {
            return;
        }

        // Seed files are staged in a plain directory; PrepareFreshPublicationCheckoutAsync imports them into
        // remote.git without a clone because each Git process costs tens of milliseconds on Windows.
        var causes = Directory.CreateDirectory(Path.Combine(_workspace.Path, "memory-repo", "causes")).FullName;
        if (history is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(causes, "debugger-timeout.json"), history.ToJsonString());
        }
        if (seedMalformedHistory)
        {
            await File.WriteAllTextAsync(Path.Combine(causes, "unselected.json"), "not JSON");
        }
    }

    protected const string ExistingGroupedIssue = """
        <!-- ci-failure-cause:debugger-timeout -->
        <!-- ci-failure-cause-type:flaky-test -->
        Operator notes: keep this.
        <!-- ci-failure-occurrences:start -->
        ## Occurrences

        | Date | Build | Job | Context |
        |------|-------|-----|----|
        <!-- ci-failure-occurrences:end -->
        """;

    protected async Task<CommandResult> RunTypedPublicationCommandAsync(
        string observedAt, string? pullRequestMode = null, string? adoptIssue = null)
    {
        var github = CreatePublicationGitHubClient();
        await PrepareFreshPublicationCheckoutAsync();
        _publicationHistoryBefore = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "refs/heads/memory/ci-failure-analysis"]);
        return await RunCommandAsync(
            ["publish", "--working-dir", _workspace.Path,
                "--evidence-dir", EvidenceDirectory, "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output"),
                "--history-dir", Path.Combine(_workspace.Path, "memory-repo"), "--repo", "microsoft/aspire",
                "--observed-at", observedAt, .. (adoptIssue is null ? Array.Empty<string>() : ["--adopt-issue", adoptIssue])],
            new Dictionary<string, string>
            {
                // Pin the mode so an ambient value on the test machine cannot change PR publication.
                [AnalyzeCiFailure.PullRequestAnalysisMode.EnvironmentVariable] = pullRequestMode ?? "",
                // Pin the analyzer run identity so check-run links don't depend on the CI run executing the tests.
                ["GITHUB_RUN_ID"] = "456",
                [AnalyzeCiFailure.AnalysisCheckRun.TokenEnvironmentVariable] = PublicationChecksToken,
            },
            () => github);
    }

    protected Task<CommandResult> RunPublicationCommandAsync(string observedAt = "2026-10-21T01:00:00Z", string? pullRequestMode = null)
    {
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        return RunTypedPublicationCommandAsync(observedAt, pullRequestMode);
    }

    protected async Task PrepareFreshPublicationCheckoutAsync()
    {
        var checkout = Path.Combine(_workspace.Path, "memory-repo");
        var remote = Path.Combine(_workspace.Path, "remote.git");
        if (!Directory.Exists(Path.Combine(_workspace.Path, ".git")))
        {
            var init = await RunProcessAsync("git", ["--no-pager", "init"]);
            Assert.True(init.ExitCode == 0, init.Output);
        }
        // Publication only reads the workspace origin through `git remote get-url`, so the URL alone is enough.
        var configure = await RunProcessAsync("git", ["--no-pager", "config", "remote.origin.url", remote]);
        Assert.True(configure.ExitCode == 0, configure.Output);
        if (!Directory.Exists(checkout))
        {
            return;
        }
        var files = new[] { "causes", "runs" }.SelectMany(name => Directory.Exists(Path.Combine(checkout, name))
            ? Directory.GetFiles(Path.Combine(checkout, name), "*.json") : []).ToArray();
        if (files.Length > 0 && !Directory.Exists(Path.Combine(checkout, ".git")))
        {
            await ImportPublicationSeedAsync(checkout, files);
        }
        else if (files.Length > 0)
        {
            // Replays reuse the checkout an earlier publication left behind. It already tracks remote.git, so commit
            // the fixture's edits on top of it and push. This also pushes any commits the earlier publication failed
            // to push, which a real later run would not see, because it clones the remote afresh.
            var branch = await RunProcessAsync("git", ["--no-pager", "-C", checkout, "checkout", "-B", "memory/ci-failure-analysis"]);
            Assert.True(branch.ExitCode == 0, branch.Output);
            var stage = await RunProcessAsync(
                "git",
                ["--no-pager", "-C", checkout, "add", "--",
                .. files.Select(file => Path.GetRelativePath(checkout, file))]);
            Assert.True(stage.ExitCode == 0, stage.Output);
            var changes = await RunProcessAsync("git", ["--no-pager", "-C", checkout, "diff", "--cached", "--name-only"]);
            Assert.True(changes.ExitCode == 0, changes.Output);
            if (changes.Output.Length > 0)
            {
                var commit = await RunProcessAsync("git", ["--no-pager", "-C", checkout, "commit", "-m", "Seed publication fixture"]);
                Assert.True(commit.ExitCode == 0, commit.Output);
            }
            var push = await RunProcessAsync("git", ["--no-pager", "-C", checkout, "push", "origin", "HEAD:refs/heads/memory/ci-failure-analysis"]);
            Assert.True(push.ExitCode == 0, push.Output);
        }
        TemporaryWorkspace.DeleteDirectoryWithRetries(new DirectoryInfo(checkout));
    }

    private async Task ImportPublicationSeedAsync(string checkout, string[] files)
    {
        // Build one commit for git fast-import (https://git-scm.com/docs/git-fast-import), for example:
        //   commit refs/heads/memory/ci-failure-analysis
        //   committer Test <test@example.invalid> now
        //   data 24
        //   Seed publication fixture
        //   M 100644 inline causes/debugger-timeout.json
        //   data 123
        //   {"id":"debugger-timeout",...}
        // `data` counts bytes, so the stream is assembled as UTF-8 bytes rather than text.
        // The commit has no `from` line, so it must create the branch: importing again onto an existing branch
        // is rejected as a non-fast-forward. Callers run this only for a checkout that has never been published.
        using var stream = new MemoryStream();
        void WriteText(string text) => stream.Write(Encoding.UTF8.GetBytes(text));
        void WriteData(byte[] data)
        {
            WriteText($"data {data.Length}\n");
            stream.Write(data);
            WriteText("\n");
        }

        WriteText("commit refs/heads/memory/ci-failure-analysis\ncommitter Test <test@example.invalid> now\n");
        WriteData(Encoding.UTF8.GetBytes("Seed publication fixture"));
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            WriteText($"M 100644 inline {Path.GetRelativePath(checkout, file).Replace('\\', '/')}\n");
            WriteData(await File.ReadAllBytesAsync(file));
        }

        var import = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git", "fast-import", "--quiet", "--date-format=now"],
            standardInput: stream.ToArray());
        Assert.True(import.ExitCode == 0, import.Output);
    }
}
