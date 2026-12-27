// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Infrastructure.Tests.TestServices;
using Xunit;

namespace Infrastructure.Tests;

public abstract partial class AnalyzeCiFailureScenario
{
    private AnalyzeCiFailure.EvidenceBundle? _preparationEvidence;
    private GitHubScenarioFixture? _collectionFixture;

    protected IReadOnlyCollection<string> CollectionRequests => _collectionFixture!.Requests;

    protected async Task<CommandResult> RunCollectionAsync(
        string scenario = "valid",
        IReadOnlyDictionary<string, string>? environment = null,
        string runId = "123",
        string? runAttempt = "2",
        bool useWorkflowAdapter = false,
        JsonObject? testJob = null)
    {
        var responses = Directory.CreateDirectory(Path.Combine(_workspace.Path, "responses")).FullName;
        var runnerFailure = scenario.StartsWith("runner-", StringComparison.Ordinal);
        var mocha = scenario.Contains("mocha", StringComparison.Ordinal) || runnerFailure;
        var jobName = scenario == "combined-custom-runner" ? "Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)" :
            scenario == "combined-split-producer" ? "Tests / No-package tests / Infrastructure-Collection (ubuntu-latest)" :
            scenario == "cancelled-build" ? "Build" :
            scenario is "runner-confirmed-loss-completed-missing-artifact" or "runner-confirmed-loss-required-missing-artifact"
                ? "Tests / No-package tests / Infrastructure (ubuntu-latest)" :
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
        var jobs = JsonNode.Parse(
            $$"""
            [{"jobs":[{"id":77,"name":{{JsonSerializer.Serialize(jobName)}},"conclusion":"failure","check_run_url":"https://api.github.com/repos/microsoft/aspire/check-runs/88","steps":[{"name":"Run tests","conclusion":"failure"}]}]},
             {"jobs":[{"id":78,"name":"Final Results","conclusion":"failure","steps":[{"name":"Check dependent jobs failed","conclusion":"failure"}]}]}]
            """)!.AsArray();
        if (testJob is not null)
        {
            jobs[0]!["jobs"]![0] = testJob.DeepClone();
        }
        if (scenario == "independent-wrappers")
        {
            jobs[1]!["jobs"] = new JsonArray(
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
        }
        if (runnerFailure || scenario is "healthy" or "cancelled-build")
        {
            var job = jobs[0]!["jobs"]![0]!;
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
        }
        if (scenario != "missing-step-number")
        {
            foreach (var page in jobs)
            {
                AnalyzeCiFailureFixtures.AddFixtureStepNumbers(page!["jobs"]!.AsArray());
            }
            if (scenario == "nonpositive-step")
            {
                jobs[0]!["jobs"]![0]!["steps"]![0]!["number"] = 0;
            }
        }
        if (scenario == "malformed-job-rows")
        {
            jobs = new JsonArray(new JsonObject { ["jobs"] = new JsonArray(null, JsonValue.Create(5)) });
        }
        var zip = Path.Combine(responses, "results.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            if (scenario is not "optional-empty-mocha" and not "runner-empty-artifact")
            {
                await WriteZipEntryAsync(
                    archive,
                    scenario == "unsafe-archive" ? "../failure.trx" :
                    scenario.StartsWith("pre-test-", StringComparison.Ordinal) ? "Build.binlog" :
                    scenario == "missing-trx" ? "ignored.txt" : mocha ? "nested/mocha.json" : "nested/failure.trx",
                    scenario is "malformed-trx" or "malformed-mocha" ? "malformed" :
                    scenario is "combined-malformed" or "combined-empty" or "combined-partial" or "combined-upload-failure"
                        ? FrameworkResult("Suite.Case(value: a/b)", "net10-execution", "Assertion failed") :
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
            ["name"] = mocha ? "extension-e2e-diagnostics-linux-x64-debug-attempt2" :
                scenario == "combined-custom-runner" ? "logs-Infrastructure-8-core-ubuntu-latest" :
                scenario == "combined-split-producer" ? "logs-Infrastructure-Collection-ubuntu-latest" : "logs-Infrastructure-ubuntu-latest",
            ["expired"] = false,
            ["created_at"] = "2026-09-04T12:01:00Z",
            ["size_in_bytes"] = new FileInfo(zip).Length,
            ["workflow_run"] = new JsonObject { ["id"] = scenario == "wrong-artifact-run" ? 999 : 123, ["head_sha"] = scenario == "wrong-artifact-sha" ? "other-sha" : "failed-sha" },
        };
        var artifacts = new JsonArray();
        if (scenario == "pre-test-stale")
        {
            artifact["created_at"] = "2026-09-04T11:59:00Z";
        }
        if (scenario == "runner-confirmed-loss-invalid-size")
        {
            artifact["size_in_bytes"] = "invalid";
        }
        if (scenario == "runner-confirmed-loss-expired")
        {
            artifact["expired"] = true;
        }
        if (scenario is not "missing-artifact" and not "optional-missing-mocha" and not "pre-test-missing" && !scenario.EndsWith("-missing-artifact", StringComparison.Ordinal) &&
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
        if (scenario.StartsWith("runner-confirmed-loss-", StringComparison.Ordinal) || scenario.StartsWith("pre-test-", StringComparison.Ordinal) ||
            scenario == "combined-two-jobs")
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
            var failedJobs = jobs[0]!["jobs"]!.AsArray();
            failedJobs.Add(new JsonObject
            {
                ["id"] = 79, ["name"] = "Tests / No-package tests / Other (ubuntu-latest)", ["conclusion"] = "failure",
                ["steps"] = new JsonArray(new JsonObject { ["number"] = 1, ["name"] = "Run tests", ["conclusion"] = "failure" }),
            });
            if (scenario == "runner-confirmed-loss-ambiguous-job")
            {
                var duplicate = failedJobs[0]!.DeepClone();
                duplicate["id"] = 80;
                duplicate.AsObject().Remove("check_run_url");
                failedJobs.Add(duplicate);
            }
        }
        JsonArray? historicalJobs = null;
        if (scenario.StartsWith("combined", StringComparison.Ordinal))
        {
            var combinedZip = Path.Combine(responses, "combined.zip");
            using (var archive = ZipFile.Open(combinedZip, ZipArchiveMode.Create))
            {
                var report = FrameworkResult(scenario == "combined-split-producer" ? "Base.MustNotAppear" : "Suite.Case(value: a/b)", "net10-execution", "Assertion failed");
                await WriteZipEntryAsync(archive, "windows-latest/testresults/Infrastructure_net10.0_20260904120100.trx",
                    FrameworkResult("PassingJob.MustNotAppear", "windows-execution", "other OS"));
                if (scenario != "combined-two-jobs")
                {
                    await WriteZipEntryAsync(archive, "ubuntu-latest/testresults/Other_net10.0_20260904120100.trx",
                        FrameworkResult("Other.MustNotAppear", "other-execution", "other job"));
                }
                if (scenario is not "combined-missing-job" and not "combined-rerun-sibling-only")
                {
                    await WriteZipEntryAsync(archive, "ubuntu-latest/testresults/Infrastructure_net10.0_20260904120100.trx", report);
                    await WriteZipEntryAsync(archive, "ubuntu-latest/testresults/Infrastructure_net11.0_20260904120100.trx",
                        scenario is "combined-malformed" or "combined-no-fallback" or "combined-fallback-download-failure" ? "malformed" : scenario == "combined-empty" ? "<TestRun />" :
                        FrameworkResult(scenario == "combined-split-producer" ? "Base.MustNotAppear" : "Suite.Case(value: a/b)", "net11-execution", "Assertion failed"));
                }
                if (scenario is "combined-rerun-sibling" or "combined-rerun-sibling-only")
                {
                    await WriteZipEntryAsync(archive, "ubuntu-latest/testresults/Infrastructure-Collection_net10.0_20260904115900.trx",
                        FrameworkResult("Sibling.MustNotAppear", "sibling-execution", "earlier attempt"));
                }
                if (scenario == "combined-split-producer")
                {
                    await WriteZipEntryAsync(archive, "ubuntu-latest/testresults/Infrastructure-Collection_net10.0_20260904120100.trx",
                        FrameworkResult("Suite.Case(value: a/b)", "split-execution", "Assertion failed"));
                }
            }
            if (scenario == "combined-invalid-zip")
            {
                await File.WriteAllTextAsync(combinedZip, "not a ZIP");
            }
            var combined = new JsonObject
            {
                ["id"] = 12, ["name"] = "All-TestResults", ["expired"] = false,
                ["created_at"] = scenario == "combined-stale" ? "2026-09-04T11:01:00Z" : "2026-09-04T12:01:00Z",
                ["size_in_bytes"] = new FileInfo(combinedZip).Length,
                ["workflow_run"] = new JsonObject { ["id"] = scenario == "combined-wrong-run" ? 999 : 123, ["head_sha"] = scenario == "combined-wrong-sha" ? "wrong-sha" : "failed-sha" },
            };
            artifacts.Add(combined);
            if (scenario == "combined-ambiguous")
            {
                artifacts.Add(combined.DeepClone());
            }
            if (scenario == "combined-source-stale")
            {
                artifact["created_at"] = "2026-09-04T11:01:00Z";
            }
            if (scenario is "combined" or "combined-custom-runner" or "combined-no-fallback" or "combined-two-jobs" or "combined-rerun-duplicate-name" or "combined-split-producer")
            {
                artifact["size_in_bytes"] = 145396275;
            }
            jobs[1]!["jobs"]![0]!["steps"] = new JsonArray(
                new JsonObject { ["number"] = 1, ["name"] = "Set up job", ["conclusion"] = "success" },
                new JsonObject { ["number"] = 2, ["name"] = "Fail if any dependent jobs failed", ["conclusion"] = "failure" },
                new JsonObject { ["number"] = 3, ["name"] = "Complete job", ["conclusion"] = "success" });
            var steps = new JsonArray(
                new JsonObject { ["number"] = 1, ["name"] = "Set up job", ["conclusion"] = "success" },
                new JsonObject { ["number"] = 2, ["name"] = "Checkout code", ["conclusion"] = "success" },
                new JsonObject { ["number"] = 3, ["name"] = "Create test results directory", ["conclusion"] = "success" });
            for (var index = 0; index < 3; index++)
            {
                steps.Add(new JsonObject
                {
                    ["number"] = index + 4,
                    ["name"] = "Run actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c",
                    ["conclusion"] = scenario == "combined-partial" && index == 1 ? "failure" : "success",
                });
            }
            steps.Add(new JsonObject
            {
                ["number"] = 7, ["name"] = "Upload test results",
                ["conclusion"] = scenario == "combined-upload-failure" ? "failure" : "success",
            });
            steps.Add(new JsonObject { ["number"] = 8, ["name"] = "Generate test results summary", ["conclusion"] = "success" });
            steps.Add(new JsonObject { ["number"] = 9, ["name"] = "Generate CI timeline", ["conclusion"] = "success" });
            steps.Add(new JsonObject { ["number"] = 10, ["name"] = "Fail if any dependency failed", ["conclusion"] = "failure" });
            steps.Add(new JsonObject { ["number"] = 11, ["name"] = "Post Checkout code", ["conclusion"] = "success" });
            steps.Add(new JsonObject { ["number"] = 12, ["name"] = "Complete job", ["conclusion"] = "success" });
            jobs[1]!["jobs"]!.AsArray().Add(new JsonObject
            {
                ["id"] = 80, ["name"] = "Tests / Final Test Results", ["conclusion"] = "failure", ["steps"] = steps,
            });
            if (scenario == "combined-twenty-uncovered-jobs")
            {
                // Twenty failed jobs whose reports are absent from the combined archive, so each needs its own
                // job archive after the combined attempt.
                for (var id = 101; id <= 120; id++)
                {
                    jobs[0]!["jobs"]!.AsArray().Add(new JsonObject
                    {
                        ["id"] = id, ["name"] = $"Tests / No-package tests / Extra{id} (ubuntu-latest)", ["conclusion"] = "failure",
                        ["steps"] = new JsonArray(new JsonObject { ["number"] = 1, ["name"] = "Run tests", ["conclusion"] = "failure" }),
                    });
                    var extraZip = Path.Combine(responses, $"extra-{id}.zip");
                    using (var archive = ZipFile.Open(extraZip, ZipArchiveMode.Create))
                    {
                        await WriteZipEntryAsync(archive, "results.trx", FrameworkResult($"Extra{id}.Failure", $"extra-{id}-execution", "real assertion"));
                    }
                    artifacts.Add(new JsonObject
                    {
                        ["id"] = id, ["name"] = $"logs-Extra{id}-ubuntu-latest", ["expired"] = false,
                        ["created_at"] = "2026-09-04T12:01:00Z", ["size_in_bytes"] = new FileInfo(extraZip).Length,
                        ["workflow_run"] = new JsonObject { ["id"] = 123, ["head_sha"] = "failed-sha" },
                    });
                }
            }
            if (scenario == "combined-split-producer")
            {
                jobs[0]!["jobs"]!.AsArray().Add(new JsonObject
                {
                    ["id"] = 79, ["name"] = "Tests / No-package tests / Infrastructure (ubuntu-latest)",
                    ["conclusion"] = "success", ["steps"] = new JsonArray(),
                });
            }
            historicalJobs = (JsonArray)jobs.DeepClone();
            if (scenario.StartsWith("combined-rerun-", StringComparison.Ordinal))
            {
                var previous = jobs[0]!["jobs"]![0]!.DeepClone();
                previous["id"] = 70;
                previous["run_attempt"] = 1;
                historicalJobs[1]!["jobs"]!.AsArray().Add(previous);
                if (scenario is "combined-rerun-sibling" or "combined-rerun-sibling-only")
                {
                    historicalJobs[1]!["jobs"]!.AsArray().Add(new JsonObject
                    {
                        ["id"] = 71, ["run_attempt"] = 1, ["name"] = "Tests / No-package tests / Infrastructure-Collection (ubuntu-latest)",
                        ["conclusion"] = "failure", ["steps"] = new JsonArray(),
                    });
                }
                if (scenario == "combined-rerun-equal-specificity")
                {
                    historicalJobs[1]!["jobs"]!.AsArray().Add(new JsonObject
                    {
                        ["id"] = 71, ["run_attempt"] = 1, ["name"] = "Tests / Package tests - Linux / Infrastructure (ubuntu-latest)",
                        ["conclusion"] = "failure", ["steps"] = new JsonArray(),
                    });
                }
            }
        }
        var artifactPages = new JsonArray(new JsonObject { ["artifacts"] = artifacts }, new JsonObject { ["artifacts"] = new JsonArray() });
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
            ["WORKFLOW_RUN_ID"] = "123",
            ["WORKFLOW_RUN_ATTEMPT"] = "2",
            ["GITHUB_OUTPUT"] = Path.Combine(_workspace.Path, "workflow-output"),
            ["INVOCATION_PATHS"] = useWorkflowAdapter ? Path.Combine(_workspace.Path, "workflow-output") : Path.Combine(_workspace.Path, "invocation-paths"),
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            variables[name] = value;
        }

        using var fixture = CollectionGitHubFixture.Create(
            _workspace.Path, responses, scenario, variables[useWorkflowAdapter ? "GITHUB_OUTPUT" : "INVOCATION_PATHS"],
            run, jobs, artifactPages, historicalJobs);
        _collectionFixture = fixture;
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
            return await RunCommandAsync(command, variables, () => CreateGitHubClient(fixture));
        }
        command.AddRange(["collect", "--repo", "microsoft/aspire", "--run-id", runId,
            "--github-output", variables["INVOCATION_PATHS"]]);
        if (scenario != "manual" && runAttempt is not null)
        {
            command.AddRange(["--run-attempt", runAttempt]);
        }

        return await RunCommandAsync(command, variables, () => CreateGitHubClient(fixture));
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
