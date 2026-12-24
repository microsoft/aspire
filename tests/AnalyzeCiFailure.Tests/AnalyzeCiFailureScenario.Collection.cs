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
        var outerloop = scenario.StartsWith("outerloop", StringComparison.Ordinal);
        var manual = scenario is "manual" or "outerloop-manual-missing-artifact";
        var scheduledWorkflow = scenario switch
        {
            "scheduled-smoke" or "scheduled-smoke-missing-artifact" => "tests-daily-smoke.yml",
            "scheduled-deployment" or "scheduled-deployment-setup" => "deployment-tests.yml",
            "scheduled-quarantine" => "tests-quarantine.yml",
            "scheduled-actionlint" => "update-actionlint.yml",
            _ => null,
        };
        var runnerFailure = scenario.StartsWith("runner-", StringComparison.Ordinal);
        var mocha = scenario.Contains("mocha", StringComparison.Ordinal) || runnerFailure;
        var jobName = scheduledWorkflow switch
        {
            "tests-daily-smoke.yml" => "CLI Smoke Test (dev)",
            "deployment-tests.yml" => "Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)",
            "tests-quarantine.yml" => "quarantine_tests / Infrastructure / Infrastructure (ubuntu-latest)",
            "update-actionlint.yml" => "Check for a newer actionlint",
            _ => outerloop ? "outerloop_tests / Infrastructure / Infrastructure (ubuntu-latest)" :
            scenario == "cancelled-build" ? "Build" :
            scenario == "runner-confirmed-loss-completed-missing-artifact" ? "Tests / No-package tests / Infrastructure (ubuntu-latest)" :
            mocha ? "Tests / VS Code extension E2E (Linux, debug)" : "Tests / No-package tests / Infrastructure (ubuntu-latest)",
        };
        var run = new JsonObject
        {
            ["id"] = scenario == "wrong-run" ? 999 : 123,
            ["run_attempt"] = scenario == "wrong-attempt" ? 3 : 2,
            ["path"] = ".github/workflows/" + (scheduledWorkflow ?? (outerloop ? "tests-outerloop.yml" : "ci.yml")),
            ["event"] = scenario switch
            {
                "main" or "outerloop-push" or "release-push" or "feature-push" => "push",
                "outerloop-pr" => "pull_request",
                "outerloop-dispatch" => "workflow_dispatch",
                _ when outerloop || scheduledWorkflow is not null || scenario == "ci-schedule" => "schedule",
                _ => "pull_request",
            },
            ["head_branch"] = scenario == "outerloop-branch" || scenario == "feature-push" ? "feature" :
                scenario == "release-push" ? "release/13.2" :
                outerloop || scheduledWorkflow is not null || scenario is "main" or "ci-schedule" ? "main" : "feature",
            ["head_sha"] = "failed-sha",
            ["workflow_id"] = 7,
            ["created_at"] = "2026-09-04T12:00:00Z",
            ["html_url"] = scenario == "newline-output"
                ? "https://github.com/microsoft/aspire/actions/runs/123\ninjected=true"
                : "https://github.com/microsoft/aspire/actions/runs/123",
            ["conclusion"] = scenario == "outerloop-success" ? "success" : "failure",
            ["pull_requests"] = new JsonArray(),
            ["head_repository"] = new JsonObject { ["owner"] = new JsonObject { ["login"] = "fork-owner" } },
            ["run_started_at"] = "2026-09-04T12:00:00Z",
            ["updated_at"] = "2026-09-04T12:02:00Z",
        };
        var jobs = JsonNode.Parse(
            $$"""
            [{"jobs":[{"id":77,"name":{{JsonSerializer.Serialize(jobName)}},"conclusion":"failure","check_run_url":"https://api.github.com/repos/microsoft/aspire/check-runs/88","steps":[{"name":"Run tests","conclusion":"failure"}]}]},
             {"jobs":[{"id":78,"name":{{JsonSerializer.Serialize(outerloop ? "outerloop_tests / Final Results" : "Final Results")}},"conclusion":"failure","steps":[{"name":"Check dependent jobs failed","conclusion":"failure"}]}]}]
            """)!.AsArray();
        if (scheduledWorkflow is not null)
        {
            jobs[0]!["jobs"]![0]!["steps"]![0]!["name"] = scenario switch
            {
                "scheduled-quarantine" => "Verify test results exist",
                "scheduled-actionlint" => "Lint handwritten workflow files",
                "scheduled-deployment-setup" => "Azure Login (OIDC)",
                "scheduled-deployment" => "Run deployment test (Deployment.EndToEnd-AzureSandboxesDeploymentTests)",
                _ => "Run smoke tests against daily build",
            };
        }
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
                    """
                    <TestRun><TestDefinitions><UnitTest id="duplicate"/><UnitTest id="duplicate"/></TestDefinitions><Results><UnitTestResult testName="Suite.Case(value: a/b)" outcome="Failed"><Output><ErrorInfo><Message>Assertion failed</Message><StackTrace>frame</StackTrace></ErrorInfo><StdErr>stderr evidence</StdErr></Output></UnitTestResult></Results></TestRun>
                    """);
                if (scenario == "scheduled-smoke")
                {
                    await WriteZipEntryAsync(archive, "testresults/other.trx",
                        FrameworkResult("Smoke.DistinctFailure", "execution-1", "Distinct assertion"));
                }
            }
            if (scenario == "outerloop-nonblocking")
            {
                await WriteZipEntryAsync(archive, "testresults/ignore-test-failures.marker", "Infrastructure");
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
            ["name"] = scheduledWorkflow switch
            {
                "tests-daily-smoke.yml" => "smoke-test-results-dev",
                "deployment-tests.yml" => "deployment-test-results-Deployment.EndToEnd-AzureSandboxesDeploymentTests",
                _ => mocha ? "extension-e2e-diagnostics-linux-x64-debug-attempt2" : "logs-Infrastructure-ubuntu-latest",
            },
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
        if (scenario.StartsWith("runner-confirmed-loss-", StringComparison.Ordinal) || scenario.StartsWith("pre-test-", StringComparison.Ordinal))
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
            ["EVENT_NAME"] = manual ? "workflow_dispatch" : "workflow_run",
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
            run, jobs, artifactPages);
        _collectionFixture = fixture;
        List<string> command = [];
        if (useWorkflowAdapter)
        {
            command.AddRange(["collect", "--repo", variables["GITHUB_REPOSITORY"],
                "--run-id", manual ? variables["MANUAL_RUN_ID"] : variables["WORKFLOW_RUN_ID"],
                "--github-output", variables["GITHUB_OUTPUT"]]);
            if (!manual)
            {
                command.AddRange(["--run-attempt", variables["WORKFLOW_RUN_ATTEMPT"]]);
            }
            return await RunCommandAsync(command, variables, () => CreateGitHubClient(fixture));
        }
        command.AddRange(["collect", "--repo", "microsoft/aspire", "--run-id", runId,
            "--github-output", variables["INVOCATION_PATHS"]]);
        if (!manual && runAttempt is not null)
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
