// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Xunit;

namespace Infrastructure.Tests;

public abstract partial class AnalyzeCiFailureScenario
{
    protected CommandResult? _publicationHistoryBefore;

    protected async Task WriteGroupedFixtureAsync(bool pullRequest = false)
    {
        var scope = pullRequest
            ? "\"run_scope\":\"pull-request\",\"pr\":{\"number\":42}"
            : "\"run_scope\":\"main\",\"pr\":null";
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,{{scope}},"verdict":"flaky-test","failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Method(value: 1/2)","job":"Tests","job_id":123,"error":"untrusted","classification":"flaky","reason":"Timeout"},{"name":"Tests.Other","job":"Tests","job_id":123,"error":"untrusted","classification":"flaky","reason":"Timeout"}],"causes":["debugger-timeout"]}""",
            pullRequest
                ? """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}"""
                : """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":123,"name":"Tests"}]""",
            "debugger-timeout.json",
            """{"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","error_pattern":"Connection timed out","job_ids":[123],"tests":[{"name":"Tests.Method(value: 1/2)","job_id":123},{"name":"Tests.Other","job_id":123}]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Method(value: 1/2)","job":"Tests","job_id":123,"result_file":"results.trx","result_format":"trx","error":"Trusted debugger timeout"},{"test":"Tests.Other","job":"Tests","job_id":123,"result_file":"results.trx","result_format":"trx","error":"Trusted debugger timeout"}]""");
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
        string? pullRequestMode = null)
    {
        await RunProcessAsync("git", ["--no-pager", "init", "--bare", "remote.git"]);
        await RunProcessAsync("git", ["--no-pager", "clone", "remote.git", "memory-repo"]);
        await RunProcessAsync("git", ["--no-pager", "-C", "memory-repo", "config", "user.name", "Test"]);
        await RunProcessAsync("git", ["--no-pager", "-C", "memory-repo", "config", "user.email", "test@example.invalid"]);
        if (history is not null)
        {
            var causes = Directory.CreateDirectory(Path.Combine(_workspace.Path, "memory-repo", "causes")).FullName;
            await File.WriteAllTextAsync(Path.Combine(causes, "debugger-timeout.json"), history.ToJsonString());
        }
        if (File.Exists(Path.Combine(_workspace.Path, "seed-unselected-malformed")))
        {
            var causes = Directory.CreateDirectory(Path.Combine(_workspace.Path, "memory-repo", "causes")).FullName;
            await File.WriteAllTextAsync(Path.Combine(causes, "unselected.json"), "not JSON");
        }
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
        var fakeGh = await CreateFakeGhAsync("""
            #!/usr/bin/env bash
            set -eu
            printf '%s\n' "$*" >> gh-calls.log
            if [ "$1" = api ]; then
              if [ -f invalidate-evidence-on-lookup ]; then
                printf 'not JSON' > ci-failure-analysis/evidence/run-context.json
                printf 'not JSON' > ci-failure-analysis/evidence/diagnostics/run.json
                printf 'not JSON' > ci-failure-analysis/evidence/diagnostics/failed-jobs.json
              fi
              if [[ "$2" = */pulls/42 ]]; then
                if [ -f pr-closed ]; then
                  printf '%s' '{"state":"closed","locked":false,"head":{"sha":"pr-head"}}'
                else
                  printf '%s' '{"state":"open","locked":false,"head":{"sha":"pr-head"}}'
                fi
              elif [[ "$2" = */actions/runs/123 ]]; then
                printf '%s' '{"id":123,"run_attempt":1,"status":"completed","conclusion":"failure","head_sha":"pr-head","workflow_id":7,"path":".github/workflows/ci.yml"}'
              elif [[ "$*" = *"issues/42/comments"* ]]; then
                if [ -f comments.json ]; then cat comments.json; else printf '[[]]'; fi
              elif [[ "$*" = *"issues/77/comments"* ]]; then
                if [ -f overflow-comments.json ]; then printf '['; cat overflow-comments.json; printf ']'; else printf '[[]]'; fi
              elif [[ "$*" = *"--method PATCH"* ]]; then
                endpoint="$4"
                while [ "$#" -gt 0 ]; do
                  if [ "$1" = --input ]; then cp "$2" published-comment-request.json; fi
                  shift
                done
                if [[ "$endpoint" = *"/issues/comments/"* ]] && [ -f overflow-comments.json ]; then
                  jq --argjson id "${endpoint##*/}" --slurpfile request published-comment-request.json \
                    'map(if .id == $id then .body = $request[0].body else . end)' overflow-comments.json > overflow-comments.updated.json
                  mv overflow-comments.updated.json overflow-comments.json
                fi
                if [[ "$endpoint" = */issues/comments/99 ]]; then
                  printf '%s' '{"id":99,"html_url":"https://github.com/microsoft/aspire/pull/42#issuecomment-99"}'
                else
                  printf '{}'
                fi
              elif [[ "$2" =~ /issues/[0-9]+$ ]]; then
                if [ -f issue-lookup-failure ]; then printf '%s\n' 'injected issue lookup failure' >&2; exit 23; fi
                if [ -f issue-details.json ]; then cat issue-details.json; else jq '.[0]' issue.json; fi
              elif [ -f issue.json ]; then printf '['; cat issue.json; printf ']'; else printf '[]'; fi
            elif [ "$1 $2" = "pr comment" ]; then
              number="$3"
              while [ "$#" -gt 0 ]; do
                if [ "$1" = --body-file ]; then cp "$2" pr-comment.md; fi
                shift
              done
              if [ "$number" = 77 ]; then
                if [ -f fail-overflow-comment-once ]; then rm fail-overflow-comment-once; exit 23; fi
                if [ ! -f overflow-comments.json ]; then printf '[]' > overflow-comments.json; fi
                id="$(jq 'length + 1000' overflow-comments.json)"
                jq --rawfile body pr-comment.md --argjson id "$id" \
                  '. + [{id:$id,body:$body,user:{login:"github-actions[bot]"}}]' overflow-comments.json > overflow-comments.updated.json
                mv overflow-comments.updated.json overflow-comments.json
                printf 'https://github.com/microsoft/aspire/issues/77#issuecomment-%s\n' "$id"
              elif [ -f comment-response ]; then cat comment-response;
              else printf 'https://github.com/microsoft/aspire/pull/42#issuecomment-123\n'; fi
            elif [ "$1 $2" = "label create" ] || [ "$1 $2" = "issue reopen" ]; then
              exit 0
            elif [ "$1 $2" = "issue create" ] || [ "$1 $2" = "issue edit" ]; then
              if [ -f fail-issue-create-once ]; then
                rm fail-issue-create-once
                printf '%s\n' 'injected issue create failure' >&2
                exit 23
              fi
              if [ -f fail-second-issue ]; then
                if [ -f first-issue-published ]; then
                  printf '%s\n' 'injected second issue failure' >&2
                  exit 23
                fi
                touch first-issue-published
              fi
              while [ "$#" -gt 0 ]; do
                if [ "$1" = --body-file ]; then cp "$2" issue-body.md; fi
                shift
              done
              if [ -f issue-body.md ] && grep -q '<!-- ci-failure-overflow:' issue-body.md; then
                jq -n --rawfile body issue-body.md \
                  '[{number:77,state:"open",locked:false,html_url:"https://github.com/microsoft/aspire/issues/77",body:$body,labels:[{name:"ci-failure-cause"}],user:{login:"github-actions[bot]"}}]' > issue.json
              fi
              printf 'https://github.com/microsoft/aspire/issues/77\n'
            else
              exit 1
            fi
            """);
        return useTypedProposal
            ? await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z", pullRequestMode)
            : await RunPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z", pullRequestMode);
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

    protected async Task<CommandResult> RunTypedPublicationCommandAsync(string fakeGh, string observedAt, string? pullRequestMode = null)
    {
        await PrepareFreshPublicationCheckoutAsync();
        _publicationHistoryBefore = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "refs/heads/memory/ci-failure-analysis"]);
        return await RunCommandAsync(
            ["publish", "--working-dir", _workspace.Path,
                "--evidence-dir", EvidenceDirectory, "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output"),
                "--history-dir", Path.Combine(_workspace.Path, "memory-repo"), "--repo", "microsoft/aspire",
                "--observed-at", observedAt],
            new Dictionary<string, string>
            {
                ["PATH"] = $"{Path.GetDirectoryName(fakeGh)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
                // Pin the mode so an ambient value on the test machine cannot change PR publication.
                [AnalyzeCiFailure.PullRequestAnalysisMode.EnvironmentVariable] = pullRequestMode ?? "",
            });
    }

    protected Task<CommandResult> RunPublicationCommandAsync(string fakeGh, string observedAt, string? pullRequestMode = null)
    {
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        return RunTypedPublicationCommandAsync(fakeGh, observedAt, pullRequestMode);
    }

    protected Task<CommandResult> RunPublicationCommandAsync(string fakeGh)
        => RunPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

    protected async Task PrepareFreshPublicationCheckoutAsync()
    {
        var checkout = Path.Combine(_workspace.Path, "memory-repo");
        var remote = Path.Combine(_workspace.Path, "remote.git");
        var init = await RunProcessAsync("git", ["--no-pager", "init"]);
        Assert.True(init.ExitCode == 0, init.Output);
        var origin = await RunProcessAsync("git", ["--no-pager", "remote", "get-url", "origin"]);
        var configure = await RunProcessAsync(
            "git",
            origin.ExitCode == 0
            ? ["--no-pager", "remote", "set-url", "origin", remote]
            : ["--no-pager", "remote", "add", "origin", remote]);
        Assert.True(configure.ExitCode == 0, configure.Output);
        if (!Directory.Exists(checkout))
        {
            return;
        }
        var files = new[] { "causes", "runs" }.SelectMany(name => Directory.Exists(Path.Combine(checkout, name))
            ? Directory.GetFiles(Path.Combine(checkout, name), "*.json") : []).ToArray();
        if (files.Length > 0)
        {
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
        Directory.Delete(checkout, recursive: true);
    }
}
