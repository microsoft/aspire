// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Infrastructure.Tests;

public abstract partial class AnalyzeCiFailureScenario
{
    private AnalyzeCiFailure.EvidenceBundle? _preparationEvidence;

    protected async Task<CommandResult> RunCollectionAsync(
        string scenario = "valid",
        IReadOnlyDictionary<string, string>? environment = null,
        string runId = "123",
        string? runAttempt = "2",
        bool useWorkflowAdapter = false)
    {
        var responses = Directory.CreateDirectory(Path.Combine(_workspace.Path, "responses")).FullName;
        var runnerFailure = scenario.StartsWith("runner-", StringComparison.Ordinal);
        var mocha = scenario.Contains("mocha", StringComparison.Ordinal) || runnerFailure;
        var jobName = scenario == "cancelled-build" ? "Build" :
            scenario == "runner-confirmed-loss-completed-missing-artifact" ? "Tests / No-package tests / Infrastructure (ubuntu-latest)" :
            mocha ? "Tests / VS Code extension E2E (Linux, debug)" : "Tests / No-package tests / Infrastructure (ubuntu-latest)";
        var run = new JsonObject
        {
            ["id"] = scenario == "wrong-run" ? 999 : 123,
            ["run_attempt"] = scenario == "wrong-attempt" ? 3 : 2,
            ["path"] = ".github/workflows/ci.yml",
            ["event"] = scenario == "main" ? "push" : "pull_request",
            ["head_branch"] = scenario == "main" ? "main" : "feature",
            ["head_sha"] = "failed-sha",
            ["workflow_id"] = 7,
            ["created_at"] = "2026-09-04T12:00:00Z",
            ["html_url"] = scenario == "newline-output"
                ? "https://github.com/microsoft/aspire/actions/runs/123\ninjected=true"
                : "https://github.com/microsoft/aspire/actions/runs/123",
            ["conclusion"] = "failure",
            ["pull_requests"] = new JsonArray(),
            ["head_repository"] = new JsonObject { ["owner"] = new JsonObject { ["login"] = "fork-owner" } },
            ["run_started_at"] = "2026-09-04T12:00:00Z",
            ["updated_at"] = "2026-09-04T12:02:00Z",
        };
        await File.WriteAllTextAsync(Path.Combine(responses, "run.json"), run.ToJsonString());
        await File.WriteAllTextAsync(
            Path.Combine(responses, "jobs.json"),
            $$"""
            [{"jobs":[{"id":77,"name":{{JsonSerializer.Serialize(jobName)}},"conclusion":"failure","check_run_url":"https://api.github.com/repos/microsoft/aspire/check-runs/88","steps":[{"name":"Run tests","conclusion":"failure"}]}]},
             {"jobs":[{"id":78,"name":"Final Results","conclusion":"failure","steps":[{"name":"Check dependent jobs failed","conclusion":"failure"}]}]}]
            """);
        if (scenario == "independent-wrappers")
        {
            var pages = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(responses, "jobs.json")))!;
            pages[1]!["jobs"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 78,
                    ["name"] = "Dependency gate",
                    ["conclusion"] = "failure",
                    ["steps"] = new JsonArray(new JsonObject { ["name"] = "Check dependent jobs failed", ["conclusion"] = "failure" }),
                },
                new JsonObject
                {
                    ["id"] = 79,
                    ["name"] = "Final Results",
                    ["conclusion"] = "failure",
                    ["steps"] = new JsonArray(),
                });
            await File.WriteAllTextAsync(Path.Combine(responses, "jobs.json"), pages.ToJsonString());
        }
        if (runnerFailure || scenario is "healthy" or "cancelled-build")
        {
            var pages = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(responses, "jobs.json")))!;
            var job = pages[0]!["jobs"]![0]!;
            job["conclusion"] = scenario switch
            {
                "runner-cancelled" or "runner-fail-fast" or "runner-cancelled-step" or "cancelled-build" => "cancelled",
                "runner-timed-out" => "timed_out",
                "healthy" => "success",
                _ => "failure",
            };
            job["steps"] = scenario is "runner-cancelled" or "cancelled-build" ? new JsonArray() : new JsonArray(
                new JsonObject { ["name"] = "Set up job", ["status"] = "completed", ["conclusion"] = "success" },
                new JsonObject
                {
                    ["name"] = "Run extension E2E tests",
                    ["status"] = scenario is "healthy" or "runner-cancelled-step" or "runner-cancelled-test-with-failed-post" or
                        "runner-timed-out-test-with-failed-post" or "runner-successful-tests-with-failed-post"
                        ? "completed" : scenario == "runner-fail-fast" ? "queued" : "in_progress",
                    ["conclusion"] = scenario switch
                    {
                        "healthy" or "runner-successful-tests-with-failed-post" => "success",
                        "runner-cancelled-step" or "runner-cancelled-test-with-failed-post" => "cancelled",
                        "runner-timed-out-test-with-failed-post" => "timed_out",
                        _ => null,
                    },
                },
                new JsonObject { ["name"] = "Upload E2E diagnostics", ["status"] = "queued", ["conclusion"] = null });
            if (scenario.EndsWith("-with-failed-post", StringComparison.Ordinal))
            {
                job["steps"]!.AsArray().Add(new JsonObject { ["name"] = "Post cleanup", ["status"] = "completed", ["conclusion"] = "failure" });
            }
            if (scenario == "runner-confirmed-loss-completed-missing-artifact")
            {
                foreach (var step in job["steps"]!.AsArray())
                {
                    step!["status"] = "completed";
                    step["conclusion"] = step["name"]!.GetValue<string>() == "Run extension E2E tests" ? "failure" : "success";
                }
            }
            await File.WriteAllTextAsync(Path.Combine(responses, "jobs.json"), pages.ToJsonString());
        }
        if (scenario != "missing-step-number")
        {
            var pages = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(responses, "jobs.json")))!.AsArray();
            foreach (var page in pages)
            {
                AnalyzeCiFailureFixtures.AddFixtureStepNumbers(page!["jobs"]!.AsArray());
            }
            if (scenario == "nonpositive-step")
            {
                pages[0]!["jobs"]![0]!["steps"]![0]!["number"] = 0;
            }
            await File.WriteAllTextAsync(Path.Combine(responses, "jobs.json"), pages.ToJsonString());
        }
        if (scenario == "malformed-job-rows")
        {
            await File.WriteAllTextAsync(Path.Combine(responses, "jobs.json"), """[{"jobs":[null,5]}]""");
        }
        var zip = Path.Combine(responses, "results.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            if (scenario is not "optional-empty-mocha" and not "runner-empty-artifact")
            {
                await WriteZipEntryAsync(
                    archive,
                    scenario == "unsafe-archive" ? "../failure.trx" : scenario == "missing-trx" ? "ignored.txt" : mocha ? "nested/mocha.json" : "nested/failure.trx",
                    scenario is "malformed-trx" or "malformed-mocha" ? "malformed" :
                    """
                    <TestRun><TestDefinitions><UnitTest id="duplicate"/><UnitTest id="duplicate"/></TestDefinitions><Results><UnitTestResult testName="Suite.Case(value: a/b)" outcome="Failed"><Output><ErrorInfo><Message>Assertion failed</Message><StackTrace>frame</StackTrace></ErrorInfo><StdErr>stderr evidence</StdErr></Output></UnitTestResult></Results></TestRun>
                    """);
            }
        }
        if (scenario is "encrypted-archive" or "zip64-archive" or "wrong-entry-count" or "wrong-crc")
        {
            var bytes = await File.ReadAllBytesAsync(zip);
            // This classic ZIP fixture has no archive comment: EOCD is the final
            // 22 bytes; central flags/CRC are at offsets 8/16 after "PK\x01\x02".
            var central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
            Assert.True(central >= 0);
            if (scenario == "encrypted-archive")
            {
                bytes[central + 8] |= 1;
            }
            else if (scenario == "wrong-crc")
            {
                bytes[central + 16] ^= 1;
            }
            else
            {
                var end = bytes.Length - 22;
                var count = scenario == "zip64-archive" ? ushort.MaxValue : (ushort)0;
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 8), count);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 10), count);
            }
            await File.WriteAllBytesAsync(zip, bytes);
        }
        var artifact = new JsonObject
        {
            ["id"] = 10,
            ["name"] = mocha ? "extension-e2e-diagnostics-linux-x64-debug-attempt2" : "logs-Infrastructure-ubuntu-latest",
            ["expired"] = false,
            ["created_at"] = "2026-09-04T12:01:00Z",
            ["size_in_bytes"] = new FileInfo(zip).Length,
            ["workflow_run"] = new JsonObject { ["id"] = scenario == "wrong-artifact-run" ? 999 : 123, ["head_sha"] = scenario == "wrong-artifact-sha" ? "other-sha" : "failed-sha" },
        };
        var artifacts = new JsonArray();
        if (scenario == "runner-confirmed-loss-invalid-size")
        {
            artifact["size_in_bytes"] = "invalid";
        }
        if (scenario == "runner-confirmed-loss-expired")
        {
            artifact["expired"] = true;
        }
        if (scenario is not "missing-artifact" and not "optional-missing-mocha" && !scenario.EndsWith("-missing-artifact", StringComparison.Ordinal) &&
            scenario != "runner-confirmed-loss-ambiguous-job" &&
            (!runnerFailure || scenario is "runner-empty-artifact" or "runner-download-failure" ||
            scenario.StartsWith("runner-confirmed-loss-", StringComparison.Ordinal)))
        {
            artifacts.Add(artifact);
            if (scenario is "duplicate-artifact" or "runner-confirmed-loss-ambiguous")
            {
                artifacts.Add(artifact.DeepClone());
            }
        }
        if (scenario.StartsWith("runner-confirmed-loss-", StringComparison.Ordinal))
        {
            var otherZip = Path.Combine(responses, "other.zip");
            using (var archive = ZipFile.Open(otherZip, ZipArchiveMode.Create))
            {
                await WriteZipEntryAsync(archive, "results.trx", FrameworkResult("Other.Failure", "other-execution", "real assertion"));
            }
            artifacts.Add(new JsonObject
            {
                ["id"] = 11, ["name"] = "logs-Other-ubuntu-latest", ["expired"] = false,
                ["created_at"] = "2026-09-04T12:01:00Z", ["size_in_bytes"] = new FileInfo(otherZip).Length,
                ["workflow_run"] = new JsonObject { ["id"] = 123, ["head_sha"] = "failed-sha" },
            });
            var pages = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(responses, "jobs.json")))!;
            pages[0]!["jobs"]!.AsArray().Add(new JsonObject
            {
                ["id"] = 79, ["name"] = "Tests / No-package tests / Other (ubuntu-latest)", ["conclusion"] = "failure",
                ["steps"] = new JsonArray(new JsonObject { ["number"] = 1, ["name"] = "Run tests", ["conclusion"] = "failure" }),
            });
            if (scenario == "runner-confirmed-loss-ambiguous-job")
            {
                var duplicate = pages[0]!["jobs"]![0]!.DeepClone();
                duplicate["id"] = 80;
                duplicate.AsObject().Remove("check_run_url");
                pages[0]!["jobs"]!.AsArray().Add(duplicate);
            }
            await File.WriteAllTextAsync(Path.Combine(responses, "jobs.json"), pages.ToJsonString());
        }
        await File.WriteAllTextAsync(
            Path.Combine(responses, "artifacts.json"),
            new JsonArray(new JsonObject { ["artifacts"] = artifacts }, new JsonObject { ["artifacts"] = new JsonArray() }).ToJsonString());
        var fakeGh = await CreateFakeGhAsync("""
            #!/usr/bin/env bash
            set -eu
            if [ -f require-final-outputs ] && grep -q '^has_work=' "$GITHUB_OUTPUT"; then
              printf '%s\n' 'Workflow outputs were written before collection finished' >&2
              exit 98
            fi
            printf '%s\n' "$*" >> gh-calls.log
            paths_file="${INVOCATION_PATHS:-$GITHUB_OUTPUT}"
            evidence_dir=$(sed -n 's/^evidence_dir=//p' "$paths_file" | head -n 1)
            if [ -f fail-outcome-write ]; then mkdir -p "$evidence_dir/collection-outcome.json"; fi
            case "$*" in
              "api --help") printf '%s' '--allow-escape-sequences' ;;
              *"actions/runs/123/attempts/2/jobs"*)
                if [ "$PR_SCENARIO" = job-list-api-failure ]; then
                  printf '%s' 'gh: Server Error (HTTP 502)' >&2
                  exit 1
                fi
                cat responses/jobs.json
                ;;
              *"actions/runs/123/attempts/2") cat responses/run.json ;;
              *"actions/runs/123/attempts/1")
                if [ "$PR_SCENARIO" = commit-already-passed ]; then conclusion=success; else conclusion=failure; fi
                printf '{"id":123,"run_attempt":1,"status":"completed","conclusion":"%s","head_sha":"failed-sha"}' "$conclusion" ;;
              *"actions/runs/123") cat responses/run.json ;;
              *"actions/workflows/7/runs"*) printf '%s' '{"total_count":1,"workflow_runs":[{"id":100,"created_at":"2026-09-04T11:00:00Z","head_sha":"successful-sha"}]}' ;;
              *"compare/successful-sha...failed-sha"*) printf '%s' '[{"status":"ahead","total_commits":1,"commits":[{"sha":"candidate-sha","commit":{"message":"Candidate"},"html_url":"https://github.com/microsoft/aspire/commit/candidate-sha"}]}]' ;;
              *"commits/candidate-sha/pulls"*) printf '%s' '[[{"number":41,"title":"Merged","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-09-04T11:30:00Z","base":{"ref":"main","repo":{"full_name":"microsoft/aspire"}}}]]' ;;
              *"commits/failed-sha/pulls"*)
                case "$PR_SCENARIO" in
                  fork*) printf '[[]]' ;;
                  ambiguous) printf '%s' '[[{"number":42,"base":{"repo":{"full_name":"microsoft/aspire"}}},{"number":43,"base":{"repo":{"full_name":"microsoft/aspire"}}}]]' ;;
                  *) printf '%s' '[[],[{"number":42,"base":{"repo":{"full_name":"microsoft/aspire"}}}]]' ;;
                esac
                ;;
              *"repos/microsoft/aspire/pulls -f state=all"*)
                if [ "$PR_SCENARIO" = fork ]; then
                  printf '%s' '[[{"number":42,"head":{"sha":"failed-sha"}}]]'
                else
                  printf '%s' '[[{"number":42,"head":{"sha":"other-sha"}}]]'
                fi
                ;;
              *"actions/jobs/77/logs"*)
                if [ "$PR_SCENARIO" = failed-noisy-logs ]; then
                  for ((i=1; i<=300; i++)); do printf 'Build FAILED: earlier failure %s\n' "$i"; done
                else
                  printf '%s\n' 'Error: token=collector-secret'
                fi
                if [ "${LOG_FAILURE:-false}" = true ]; then printf '%s\n' 'fetch failed: token=collector-secret' >&2; exit 23; fi
                ;;
              *"actions/jobs/79/logs"*) printf '%s\n' 'Other test failure' ;;
              *"check-runs/88/annotations"*)
                case "$PR_SCENARIO" in
                  runner-missing-diagnostics) printf '%s\n' 'injected annotations lookup failure' >&2; exit 23 ;;
                  runner-confirmed-loss*) printf '%s' '[[{"message":"The hosted runner lost communication with the server."}],[]]' ;;
                  runner-fail-fast) printf '%s' '[[{"message":"Cancelled after another matrix job failed"}],[]]' ;;
                  runner-*) printf '%s' '[[{"message":"Runner lost communication"}],[]]' ;;
                  *) printf '%s' '[[],[]]' ;;
                esac
                ;;
              *"pulls/42/files"*) printf '%s' '[[{"filename":"first.cs","status":"modified"}],[{"filename":"second.cs","status":"added"}]]' ;;
              *"pulls/42")
                if [ "$PR_SCENARIO" = missing-pr-metadata ]; then printf 'not JSON';
                elif [ "$PR_SCENARIO" = wrong-pr-metadata ]; then printf '{"number":43,"title":"Wrong PR"}';
                else printf '%s' '{"number":42,"title":"PR","state":"open","locked":false,"user":{"login":"user"},"head":{"ref":"feature"},"base":{"ref":"main"}}'; fi ;;
              *"actions/runs/123/artifacts"*)
                if [[ "$PR_SCENARIO" = write-evidence-failure* ]]; then mkdir "$evidence_dir/evidence.json"; fi
                cat responses/artifacts.json ;;
              *"actions/artifacts/10/zip")
                if [ "$PR_SCENARIO" = runner-download-failure ]; then printf '%s\n' 'injected download failure' >&2; exit 23; fi
                cat responses/results.zip ;;
              *"actions/artifacts/11/zip") cat responses/other.zip ;;
              *) printf 'Unexpected gh arguments: %s\n' "$*" >&2; exit 99 ;;
            esac
            """);
        Assert.Equal(0, (await RunProcessAsync("git", ["--no-pager", "init"])).ExitCode);
        Assert.Equal(0, (await RunProcessAsync("git", ["--no-pager", "init", "--bare", "remote.git"])).ExitCode);
        Assert.Equal(
            0,
            (await RunProcessAsync(
                "git",
                ["--no-pager", "remote", "add", "origin",
            Path.Combine(_workspace.Path, scenario == "history-transport" ? "missing.git" : "remote.git")])).ExitCode);
        if (scenario.StartsWith("stored-history", StringComparison.Ordinal))
        {
            Assert.Equal(0, (await RunProcessAsync("git", ["--no-pager", "clone", "remote.git", "history-seed"])).ExitCode);
            var causes = Directory.CreateDirectory(Path.Combine(_workspace.Path, "history-seed", "causes")).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(causes, "keyless-infra.json"),
                """{"id":"keyless-infra","type":"infra-failure","error_pattern":"HTTP 504","occurrences":[{"run_id":11}]}""");
            await File.WriteAllTextAsync(
                Path.Combine(causes, "opaque-test.json"),
                """{"id":"opaque-test","type":"flaky-test","test_name":"Opaque/A/B","occurrences":[{"run_id":12}]}""");
            if (scenario is "stored-history-invalid-utf8" or "stored-history-utf16")
            {
                var name = scenario == "stored-history-utf16" ? "evidence.json" : "unreadable.json";
                await File.WriteAllBytesAsync(Path.Combine(causes, name), HistoricalAttachmentBytes(scenario == "stored-history-utf16"));
                Assert.Equal(0, (await RunProcessAsync("git", ["--no-pager", "-C", "history-seed", "add", "--", "causes/" + name])).ExitCode);
            }
            Assert.Equal(
                0,
                (await RunProcessAsync(
                    "git",
                    ["--no-pager", "-C", "history-seed", "add", "--",
                "causes/keyless-infra.json", "causes/opaque-test.json"])).ExitCode);
            Assert.Equal(
                0,
                (await RunProcessAsync(
                    "git",
                    ["--no-pager", "-C", "history-seed",
                "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Seed history fixture"])).ExitCode);
            Assert.Equal(
                0,
                (await RunProcessAsync(
                    "git",
                    ["--no-pager", "-C", "history-seed",
                "push", "origin", "HEAD:memory/ci-failure-analysis"])).ExitCode);
        }

        var variables = new Dictionary<string, string>
        {
            ["REPO"] = "invalid-ambient-repository",
            ["GITHUB_REPOSITORY"] = useWorkflowAdapter ? "microsoft/aspire" : "invalid-ambient-repository",
            ["GITHUB_ACTIONS"] = useWorkflowAdapter ? "true" : "",
            ["EVENT_NAME"] = scenario == "manual" ? "workflow_dispatch" : "workflow_run",
            ["MANUAL_RUN_ID"] = "123",
            ["LOG_FAILURE"] = scenario is "failed-logs" or "failed-noisy-logs" or "runner-missing-diagnostics" ? "true" : "false",
            ["PR_SCENARIO"] = scenario,
            ["WORKFLOW_RUN_ID"] = "123",
            ["WORKFLOW_RUN_ATTEMPT"] = "2",
            ["GITHUB_OUTPUT"] = Path.Combine(_workspace.Path, "workflow-output"),
            ["INVOCATION_PATHS"] = useWorkflowAdapter ? Path.Combine(_workspace.Path, "workflow-output") : Path.Combine(_workspace.Path, "invocation-paths"),
            ["PATH"] = $"{Path.GetDirectoryName(fakeGh)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            variables[name] = value;
        }

        List<string> command = [];
        if (useWorkflowAdapter)
        {
            command.AddRange(["collect", "--repo", variables["GITHUB_REPOSITORY"],
                "--run-id", scenario == "manual" ? variables["MANUAL_RUN_ID"] : variables["WORKFLOW_RUN_ID"],
                "--github-output", variables["GITHUB_OUTPUT"]]);
            if (scenario != "manual")
            {
                command.AddRange(["--run-attempt", variables["WORKFLOW_RUN_ATTEMPT"]]);
            }
            return await RunCommandAsync(command, variables);
        }
        command.AddRange(["collect", "--repo", "microsoft/aspire", "--run-id", runId,
            "--github-output", variables["INVOCATION_PATHS"]]);
        if (scenario != "manual" && runAttempt is not null)
        {
            command.AddRange(["--run-attempt", runAttempt]);
        }

        return await RunCommandAsync(command, variables);
    }

    protected static string FrameworkResult(string name, string execution, string error)
        => $$"""
            <TestRun><Results><UnitTestResult testName="{{name}}" executionId="{{execution}}" outcome="Failed">
            <Output><ErrorInfo><Message>{{error}}</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>
            """;

    protected async Task<string> WritePreparationFixtureAsync(string format = "trx", string job = "Tests")
    {
        await WriteGroupedFixtureAsync();
        _preparationEvidence = AnalyzeCiFailureFixtures.Read(_workspace.Path).Evidence;
        var data = EvidenceDirectory;
        await File.WriteAllTextAsync(
            Path.Combine(data, "diagnostics/selected-test-result-artifacts.json"),
            JsonSerializer.Serialize(new[] { new { id = 8, name = "selected-results", job, format } }));
        return Directory.CreateDirectory(Path.Combine(data, "test-results", "8")).FullName;
    }

    protected async Task<CommandResult> RunPreparationAsync()
    {
        var paths = new AnalyzeCiFailure.EvidencePaths(EvidenceDirectory);
        var state = AnalyzeCiFailure.CiFailureJson.ReadContract<AnalyzeCiFailureFixtures.TestEvidenceState>(Path.Combine(paths.RootDirectory, "test-evidence.json"))?.State
            ?? AnalyzeCiFailure.EvidenceState.Unavailable;
        System.Collections.Immutable.ImmutableArray<AnalyzeCiFailure.CollectedTestFailure> failures = [];
        var basis = _preparationEvidence ?? throw new InvalidOperationException("Create a preparation fixture before parsing results.");
        var jobs = basis.Jobs;
        string diagnostic = "";
        if (state == AnalyzeCiFailure.EvidenceState.Complete)
        {
            try
            {
                var jobData = (JsonArray)AnalyzeCiFailure.CiFailureJson.Read(paths.FailedJobs)!;
                AnalyzeCiFailureFixtures.AddFixtureStepNumbers(jobData);
                jobs = AnalyzeCiFailure.CollectionProjection.ProjectJobs(jobData);
                var selected = AnalyzeCiFailure.CiFailureJson.ReadContract<System.Collections.Immutable.ImmutableArray<AnalyzeCiFailure.TestResultArtifactRecord>>(paths.SelectedTestArtifacts);
                var artifacts = selected.Select(artifact => new AnalyzeCiFailure.SelectedTestArtifact(
                    new AnalyzeCiFailure.WorkflowArtifact(JsonNode.Parse(artifact.Id!.Value.GetRawText()), artifact.Name, SizeInBytes: null, Expired: false, CreatedAt: null),
                    new AnalyzeCiFailure.TestArtifactExpectation(
                        artifact.Job!,
                        artifact.Name!,
                        artifact.Format!.Value,
                        artifact.Format == AnalyzeCiFailure.TestArtifactFormat.Trx
                            ? AnalyzeCiFailure.TestEvidencePolicy.Required : AnalyzeCiFailure.TestEvidencePolicy.OptionalDiagnostics))).ToArray();
                failures = AnalyzeCiFailure.TestFailureReader.ConsolidateFailures(AnalyzeCiFailure.TestFailureReader.Read(Path.Combine(paths.RootDirectory, "test-results"), jobs, artifacts));
                var projection = AnalyzeCiFailure.PublicationEvidenceProjection.ProjectTestFailures(basis with
                {
                    Jobs = jobs,
                    TestEvidence = basis.TestEvidence with { State = state, Failures = failures },
                });
                AnalyzeCiFailure.CiFailureJson.WriteContract(Path.Combine(paths.RootDirectory, "test-failures.json"), projection);
            }
            catch (Exception ex) when (ex is AnalyzeCiFailure.ValidationException or IOException or JsonException or InvalidOperationException or NullReferenceException or InvalidCastException)
            {
                state = AnalyzeCiFailure.EvidenceState.Unavailable;
                File.Delete(Path.Combine(paths.RootDirectory, "test-failures.json"));
                diagnostic = "::error::" + AnalyzeCiFailure.CiFailureJson.Display(ex.Message);
            }
        }
        AnalyzeCiFailure.CiFailureJson.WriteContract(Path.Combine(paths.RootDirectory, "test-evidence.json"), new AnalyzeCiFailureFixtures.TestEvidenceState(state));
        var attachments = Directory.GetFiles(paths.RootDirectory, "*", SearchOption.AllDirectories)
            .Where(file => file.StartsWith(paths.PriorCausesDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal) || file.EndsWith(".log", StringComparison.Ordinal))
            .ToImmutableDictionary(
                file => Path.GetRelativePath(paths.RootDirectory, file).Replace(Path.DirectorySeparatorChar, '/'),
                file => new AnalyzeCiFailure.CollectedAttachment(File.ReadAllBytes(file).ToImmutableArray()));
        var catalogue = AnalyzeCiFailure.PriorCauseCatalogue.BuildIndex(attachments, failures);
        AnalyzeCiFailure.CiFailureJson.WriteContract(paths.PriorCauseIndex, catalogue);
        var bundle = basis with { Jobs = jobs, TestEvidence = basis.TestEvidence with { State = state, Failures = failures } };
        var input = AnalyzeCiFailure.WorkflowFailureDiagnosisContextBuilder.Build(new(bundle, attachments, catalogue));
        await File.WriteAllTextAsync(paths.Bundle, AnalyzeCiFailure.TransientJson.Write(bundle));
        await File.WriteAllTextAsync(paths.Summary, input.Summary);
        return new(state == AnalyzeCiFailure.EvidenceState.Unavailable ? 1 : 0, diagnostic);
    }

    protected static byte[] HistoricalAttachmentBytes(bool utf16) => !utf16 ? [0xff, 0x7b, 0x7d] :
        Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("""{"id":"evidence","type":"infra-failure","title":"Legacy UTF-16","error_pattern":"HTTP 504","custom":{"keep":true}}""")).ToArray();
}
