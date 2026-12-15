// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class AnalyzeCiFailureValidationTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [RequiresTools(["bash", "jq"])]
    [InlineData("run-context.json", """{"run_scope":"main","run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""")]
    [InlineData("run.json", """{"id":999,"id":123,"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""")]
    [InlineData("test-evidence.json", """{"state":"unavailable","state":"complete"}""")]
    [InlineData("history/causes/flaky.json", """{"test_name":"Tests.Flaky","type":"infra-failure","type":"flaky-test"}""")]
    public async Task AnalysisValidatorRejectsDuplicateVersionedFactsButRetainsDurableReaderTolerance(string file, string json)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","classification":"flaky","reason":"Intermittent"}],"causes":["flaky"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky.json",
            CreateCause("flaky", "flaky-test", jobId: 123));
        if (file.StartsWith("history/causes/", StringComparison.Ordinal))
        {
            var path = Path.Combine(EvidenceDirectory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, json.Replace("{", """{"id":"flaky",""", StringComparison.Ordinal));
            Assert.Equal(0, (await RunValidationScriptAsync("")).ExitCode);
            return;
        }
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var text = AnalyzeCiFailure.TransientJson.Write(evidence);
        var field = file == "test-evidence.json" ? "\"state\": \"complete\"" : "\"schema_version\": 1";
        text = text.Replace(field, field + "," + field, StringComparison.Ordinal);
        var result = await RunStrictValidationAsync(text, AnalyzeCiFailure.TransientJson.Write(proposal));
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("duplicate decoded property", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [RequiresTools(["bash", "jq"])]
    [InlineData("verdict", "flaky-test\0")]
    [InlineData("verdict", "flaky\0-test")]
    [InlineData("verdict", "flaky-test\n")]
    [InlineData("analysis-scope", "main\0\n")]
    [InlineData("context-scope", "main\0\n")]
    public async Task AnalysisValidatorRejectsShellCoercedScopeAndRemovedVerdict(string target, string value)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"main","verdict":"flaky-test","pr":null,"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","classification":"flaky","reason":"Intermittent"}],"causes":["flaky"]}""",
            """{"run_id":123,"run_scope":"main"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky.json",
            CreateCause("flaky", "flaky-test", jobId: 123));
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var trusted = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(evidence))!;
        var decision = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        if (target == "context-scope")
        {
            trusted["run"]!["scope"] = value;
        }
        else
        {
            decision[target == "verdict" ? "verdict" : "run_scope"] = value;
        }
        var result = await RunStrictValidationAsync(trusted.ToJsonString(), decision.ToJsonString());
        Assert.Equal(1, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AgentCauseDirectoriesCannotAddPublicationAuthority()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":123,"name":"Build"}]""");
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "ghost.json"));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.True(Directory.Exists(Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "ghost.json")));
    }

    [Theory]
    [RequiresTools(["bash", "jq"])]
    [InlineData("\"null\"")]
    [InlineData("\"null\\n\\n\"")]
    [InlineData("\"n\\u0000ull\"")]
    [InlineData("\"null\\n\\u0000\"")]
    public async Task DecisionOnlyProposalRejectsRepeatedPrMetadata(string pr)
    {
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,"run_scope":"main","verdict":"transient-infra","pr":{{pr}},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["infra"]}""",
            """{"run_id":123,"run_scope":"main"}""",
            """[{"id":123,"name":"Build"}]""",
            "infra.json",
            CreateCause("infra", "infra-failure", jobId: 123));

        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var text = AnalyzeCiFailure.TransientJson.Write(proposal).TrimEnd();
        text = text[..^1] + ",\"pr\":" + pr + "}";
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), text);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Cannot decode", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorPreservesSerializedJobIdentity()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123.0,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":123,"name":"Build"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("positive 64-bit integer ID", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [RequiresTools(["bash", "jq"])]
    [InlineData("123.000000000000000001", 1)]
    [InlineData("123.00000000000001", 1)]
    [InlineData("1e-400", 1)]
    [InlineData("1e400", 1)]
    public async Task AnalysisValidatorRejectsRoundedOrNoncanonicalIdentifiers(string id, int expectedExitCode)
    {
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,"run_scope":"main","verdict":"transient-infra","pr":null,"failed_jobs":[{"id":{{id}},"classification":"transient-infra"}],"failed_tests":[],"causes":["infra"]}""",
            """{"run_id":123,"run_scope":"main"}""",
            $$"""[{"id":{{id}},"name":"Build"}]""",
            "infra.json",
            $$"""{"id":"infra","type":"infra-failure","title":"Infra","error_pattern":"boom","job_ids":[{{id}}]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(expectedExitCode, result.ExitCode);
        if (expectedExitCode != 0)
        {
            Assert.Contains("positive 64-bit integer ID", result.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMalformedPropertyNameWithoutStackTrace()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"","bad\ud800":0}""",
            """[{"id":123,"name":"Build"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(1, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
        Assert.False(result.Output.Contains(" at ", StringComparison.Ordinal));
    }

    [Theory]
    [RequiresTools(["bash", "jq"])]
    [InlineData("\"123\"", "false", "false", "123.0")]
    [InlineData("123", "null", "\"reason\"", "1.23e2")]
    public async Task DecisionProposalRejectsLooseScalarAndUnknownFields(
        string runId,
        string subjectPr,
        string reason,
        string jobId)
    {
        await WriteGroupedFixtureAsync();
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        node["run"]!["id"] = System.Text.Json.Nodes.JsonNode.Parse(runId);
        node["jobs"]![0]!["job_id"] = System.Text.Json.Nodes.JsonNode.Parse(jobId);
        node["jobs"]![0]!["reason"] = System.Text.Json.Nodes.JsonNode.Parse(reason);
        node["pr"] = System.Text.Json.Nodes.JsonNode.Parse(subjectPr);
        node["unknown"] = new System.Text.Json.Nodes.JsonObject { ["keep"] = true };
        var text = node.ToJsonString();
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), text);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Cannot decode", result.Output, StringComparison.Ordinal);
        Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output", "proposal.json")));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AcquisitionRejectsFractionalJobIds()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123.5,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":123.5,"name":"Build"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("positive 64-bit integer ID", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorKeepsDistinctLargeJobIds()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":9007199254740992,"classification":"code-issue"},{"id":9007199254740993,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":9007199254740992,"name":"Build"},{"id":9007199254740993,"name":"Tests"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsSubstitutedLargeJobId()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":9007199254740992,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":9007199254740993,"name":"Build"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("::error::Analysis failed-job IDs do not match the trusted failed jobs; classify every collected job exactly once without unknown or duplicate IDs.\n", result.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMalformedTrustedUnicodeWithoutStackTrace()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"\ud800","pr_numbers":""}""",
            """[{"id":123,"name":"Build"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("::error::JSON contains malformed Unicode text\n", result.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAllowsMultipleCausesForSameTestAndJob()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","classification":"flaky","reason":"Intermittent"}],"causes":["first","second"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            new Dictionary<string, string>
            {
                ["first.json"] = CreateCause("first", "flaky-test", jobId: 123),
                ["second.json"] = CreateCause("second", "flaky-test", jobId: 123),
            });

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMismatchedTrustedScope()
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        evidence = evidence with { Run = evidence.Run with { Scope = AnalyzeCiFailure.RunScope.Main } };
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), AnalyzeCiFailure.TransientJson.Write(proposal));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::The evidence scope, event, branch, PR, and main context do not agree.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorSkipsPrCommentBudgetWithoutTrustedSubjectPr()
    {
        var failedJobs = Enumerable.Range(start: 1, count: 150)
            .Select(index => new
            {
                id = index,
                classification = "code-issue",
                reason = new string('r', count: 500),
            })
            .ToArray();
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123,
                run_scope = "pull-request",
                verdict = "code-issue",
                pr = (object?)null,
                failed_jobs = failedJobs,
                failed_tests = Array.Empty<object>(),
                causes = Array.Empty<string>(),
            }),
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            JsonSerializer.Serialize(
                failedJobs.Select(job => new { job.id, name = $"Job {job.id}" })));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorKeepsRejectedVerdictOnOneWorkflowCommandLine()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"invalid\n::add-mask::injected","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""");

        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        node["verdict"] = "invalid\n::add-mask::injected";
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), node.ToJsonString());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Theory]
    [PlatformSpecific(TestPlatforms.AnyUnix)]
    [InlineData("not-json")]
    [InlineData("""{"id":"nuget-timeout","type":"infra-failure","job_ids":[123]}""")]
    [InlineData("""{"id":"nuget-timeout","type":"infra-failure","title":"Failure","error_pattern":"boom","job_ids":[123]}""")]
    [RequiresTools(["bash", "jq"])]
    public async Task RejectedCausePayloadsDoNotEmitWorkflowCommands(string cause)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "invalid\n::warning::injected.json",
            cause);

        CommandResult result;
        if (cause == "not-json" || System.Text.Json.Nodes.JsonNode.Parse(cause)?["title"] is null)
        {
            result = await RunValidationScriptAsync("");
        }
        else
        {
            var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
            var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
            node["causes"]![0]!["invalid\n::warning::injected"] = true;
            result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), node.ToJsonString());
        }

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorKeepsRejectedCauseTypeOnOneWorkflowCommandLine()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"invalid\n::warning::injected","title":"Failure","error_pattern":"boom","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorKeepsRejectedPriorCauseTypeOnOneWorkflowCommandLine()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"Failure","error_pattern":"boom","job_ids":[123]}""");
        var priorCausesDirectory = Directory.CreateDirectory(
            Path.Combine(EvidenceDirectory, "history/causes")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(priorCausesDirectory, "nuget-timeout.json"),
            """{"id":"nuget-timeout","type":"invalid\n::warning::injected"}""");

        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var cause = proposal.Causes[0];
        proposal = proposal with
        {
            Causes = [new AnalyzeCiFailure.ExistingCauseProposal { Id = "nuget-timeout", JobIds = cause.JobIds, TestRefs = cause.TestRefs, Reason = cause.Reason }],
        };
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), AnalyzeCiFailure.TransientJson.Write(proposal));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task ExistingCauseCanBindAnotherCurrentTestWithoutChangingItsLegacyLabel()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.New","job":"Tests","error":"boom","stack_trace":"frame","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.New","error_pattern":"boom","job_ids":[123]}""");
        var priorCausesDirectory = Directory.CreateDirectory(
            Path.Combine(EvidenceDirectory, "history/causes")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(priorCausesDirectory, "flaky-failure.json"),
            """{"id":"flaky-failure","type":"flaky-test","title":"Stored failure","test_name":"Tests.Original","error_pattern":"old"}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            """{"id":"flaky-failure","type":"flaky-test","title":"Stored failure","test_name":"Tests.Original","error_pattern":"old"}""",
            await File.ReadAllTextAsync(Path.Combine(priorCausesDirectory, "flaky-failure.json")));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFailedTestWithoutTrustedEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Invented","job":"Tests","error":"invented","stack_trace":"invented frame","classification":"flaky","reason":"Invented"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Invented","error_pattern":"invented","job_ids":[123]}""",
            writeTrustedTestFailures: false);

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Analysis failed_tests do not match trusted test failure evidence",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFlakyCausesWithSwappedJobs()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"},{"id":2,"classification":"flaky-test"}],
             "failed_tests":[
               {"name":"Tests.First","job":"First job","error":"first","stack_trace":"","classification":"flaky","reason":"Intermittent"},
               {"name":"Tests.Second","job":"Second job","error":"second","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["first-failure","second-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"First job"},{"id":2,"name":"Second job"}]""",
            new Dictionary<string, string>
            {
                ["first-failure.json"] =
                    """{"id":"first-failure","type":"flaky-test","title":"First failure","test_name":"Tests.First","error_pattern":"first","job_ids":[2]}""",
                ["second-failure.json"] =
                    """{"id":"second-failure","type":"flaky-test","title":"Second failure","test_name":"Tests.Second","error_pattern":"second","job_ids":[1]}""",
            });

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Every cause job must contain a referenced test observation",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFlakyTestWithoutMatchingCause()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":123,"classification":"flaky-test"}],
             "failed_tests":[
               {"name":"Tests.First","job":"Tests","error":"first","stack_trace":"","classification":"flaky","reason":"Intermittent"},
               {"name":"Tests.Second","job":"Tests","error":"second","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["first-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "first-failure.json",
            """{"id":"first-failure","type":"flaky-test","title":"First failure","test_name":"Tests.First","error_pattern":"first","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Every flaky test and job observation must be covered by a matching cause",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsCompleteFlakyCoverageWithDuplicateJobNames()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"},{"id":2,"classification":"flaky-test"}],
             "failed_tests":[
               {"name":"Tests.First","job":"Tests","error":"first","stack_trace":"","classification":"flaky","reason":"Intermittent"},
               {"name":"Tests.Second","job":"Tests","error":"second","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["first-failure","second-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"},{"id":2,"name":"Tests"}]""",
            new Dictionary<string, string>
            {
                ["first-failure.json"] =
                    """{"id":"first-failure","type":"flaky-test","title":"First failure","test_name":"Tests.First","error_pattern":"first","job_ids":[1]}""",
                ["second-failure.json"] =
                    """{"id":"second-failure","type":"flaky-test","title":"Second failure","test_name":"Tests.Second","error_pattern":"second","job_ids":[2]}""",
            });
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.First","job":"Tests","job_id":1,"error":"first"},{"test":"Tests.Second","job":"Tests","job_id":2,"error":"second"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRedactsCredentialsWhenRebuildingDiagnosticsFromTrustedArtifacts()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"agent paraphrase","stack_trace":"agent frame","standard_output":"agent stdout","standard_error":"agent stderr","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Flaky","error_pattern":"Trusted error","job_ids":[123]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Flaky","job":"Tests","error":"Trusted\r\nerror\u001b[31m","stack_trace":"trusted\r\nframe","standard_output":"Authorization: Bearer artifact-secret\r\nassertion context","standard_error":"Server=db;Password='artifact-secret';Timeout=30"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        using var analysis = JsonDocument.Parse(AnalyzeCiFailure.CiFailureJson.Serialize(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Report));
        var failedTest = analysis.RootElement.GetProperty("failed_tests")[0];
        Assert.Equal("Trusted\nerror", failedTest.GetProperty("error").GetString());
        Assert.Equal("trusted\nframe", failedTest.GetProperty("stack_trace").GetString());
        Assert.Equal(
            "Authorization: Bearer [REDACTED]\nassertion context",
            failedTest.GetProperty("standard_output").GetString());
        Assert.Equal(
            "Server=db;Password='[REDACTED]';Timeout=30",
            failedTest.GetProperty("standard_error").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFailedTestAttributedToAnotherJob()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"code-issue"},{"id":2,"classification":"code-issue"}],
             "failed_tests":[{"name":"Tests.Failed","job":"Second job","error":"agent copy","stack_trace":"agent frame","classification":"code-issue","reason":"Deterministic"}],
             "causes":[]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"First job"},{"id":2,"name":"Second job"}]""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Failed","job":"First job","error":"trusted","stack_trace":"trusted frame"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Analysis failed_tests do not match trusted test failure evidence",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorBindsSameTestNameIndependentlyByJob()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"},{"id":2,"classification":"flaky-test"}],
             "failed_tests":[
               {"name":"Tests.Flaky","job":"Linux tests","error":"agent copy","stack_trace":"agent frame","classification":"flaky","reason":"Intermittent"},
               {"name":"Tests.Flaky","job":"Windows tests","error":"agent copy","stack_trace":"agent frame","classification":"flaky","reason":"Intermittent"}],
             "causes":["flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Linux tests"},{"id":2,"name":"Windows tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Flaky","error_pattern":"failure","job_ids":[1,2]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """
            [
              {"test":"Tests.Flaky","job":"Linux tests","error":"linux failure","stack_trace":"linux frame"},
              {"test":"Tests.Flaky","job":"Windows tests","error":"windows failure","stack_trace":"windows frame"}
            ]
            """);

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        using var analysis = JsonDocument.Parse(AnalyzeCiFailure.CiFailureJson.Serialize(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Report));
        Assert.Collection(
            analysis.RootElement.GetProperty("failed_tests").EnumerateArray(),
            failedTest =>
            {
                Assert.Equal("Linux tests", failedTest.GetProperty("job").GetString());
                Assert.Equal("linux failure", failedTest.GetProperty("error").GetString());
            },
            failedTest =>
            {
                Assert.Equal("Windows tests", failedTest.GetProperty("job").GetString());
                Assert.Equal("windows failure", failedTest.GetProperty("error").GetString());
            });
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFailedTestForUnknownJob()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[{"name":"Tests.Failed","job":"Unknown","error":"boom","stack_trace":"","classification":"code-issue","reason":"Deterministic"}],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Each test failure needs an opaque reference, a collected job, all diagnostic strings, and at least one valid result source.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsUnavailableTestEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"timed out","job_ids":[123]}""",
            testEvidenceState: "unavailable");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Test evidence is unavailable; diagnosis may continue, but publication and reruns are not authorized.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsNotApplicableTestEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Build"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"timed out","job_ids":[123]}""",
            testEvidenceState: "not-applicable");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsOmittedTrustedTestFailure()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"timed out","job_ids":[123]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Failed","job":"Tests","error":"boom","stack_trace":"frame"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Analysis failed_tests do not match trusted test failure evidence",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFlakyCauseForDifferentTest()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Other","error_pattern":"boom","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Every cause job must contain a referenced test observation",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsEmptyFailedTestName()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"","error_pattern":"boom","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Collected test failures must have a nonempty test name.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsIdenticalTrustedTestEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"agent copy","stack_trace":"agent frame","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Flaky","error_pattern":"boom","job_ids":[123]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Flaky","job":"Tests","execution_id":"copied-execution","error":"trusted","stack_trace":"frame"},{"test":"Tests.Flaky","job":"Tests","execution_id":"copied-execution","error":"trusted","stack_trace":"frame"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsConflictingTrustedTestEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"agent copy","stack_trace":"agent frame","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Flaky","error_pattern":"boom","job_ids":[123]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Flaky","job":"Tests","error":"linux failure","stack_trace":"linux frame"},{"test":"Tests.Flaky","job":"Tests","error":"windows failure","stack_trace":"windows frame"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Analysis failed_tests do not match trusted test failure evidence",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsDuplicateReportedAndTrustedTestPairs()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"first","stack_trace":"first frame","classification":"flaky","reason":"Intermittent"},{"name":"Tests.Flaky","job":"Tests","error":"second","stack_trace":"second frame","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","test_name":"Tests.Flaky","error_pattern":"boom","job_ids":[123]}""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "test-failures.json"),
            """[{"test":"Tests.Flaky","job":"Tests","error":"first","stack_trace":"first frame"},{"test":"Tests.Flaky","job":"Tests","error":"second","stack_trace":"second frame"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Analysis failed_tests do not match trusted test failure evidence",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsMoreThanTenFullyCoveredCauses()
    {
        var causeIds = Enumerable.Range(start: 1, count: 11).Select(index => $"cause-{index}").ToArray();
        var causes = causeIds.ToDictionary(
            causeId => $"{causeId}.json",
            causeId => CreateCause(causeId, "infra-failure", jobId: 123));
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123,
                run_scope = "pull-request",
                verdict = "transient-infra",
                pr = new { number = 42 },
                failed_jobs = new[] { new { id = 123, classification = "transient-infra" } },
                failed_tests = Array.Empty<object>(),
                causes = causeIds,
            }),
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            causes);

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task ExtraPerCauseFilesCannotChangeTheTenInlineCauseProposal()
    {
        var causeIds = Enumerable.Range(start: 1, count: 10).Select(index => $"cause-{index}").ToArray();
        var causes = causeIds.ToDictionary(
            causeId => $"{causeId}.json",
            causeId => CreateCause(causeId, "infra-failure", jobId: 123));
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123,
                run_scope = "pull-request",
                verdict = "transient-infra",
                pr = new { number = 42 },
                failed_jobs = new[] { new { id = 123, classification = "transient-infra" } },
                failed_tests = Array.Empty<object>(),
                causes = causeIds,
            }),
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            causes);
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "unreferenced.json"), "not-json");
        var result = await RunCommandAsync(["validate", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path,
            "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output")]);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsPrCommentThatOmitsJobsToFitTheBudget()
    {
        var failedJobs = Enumerable.Range(start: 1, count: 150)
            .Select(index => new
            {
                id = index,
                classification = "code-issue",
                reason = new string('r', count: 500),
            })
            .ToArray();
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123,
                run_scope = "pull-request",
                verdict = "code-issue",
                pr = new { number = 42 },
                failed_jobs = failedJobs,
                failed_tests = Array.Empty<object>(),
                causes = Array.Empty<string>(),
            }),
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            JsonSerializer.Serialize(
                failedJobs.Select(job => new { job.id, name = $"Job {job.id}" })));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        // 150 jobs with 500-character reasons exceed the budget, so the report lists the leading jobs that fit.
        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRequiresTrustedRunMetadataForPrComment()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""");
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        File.Delete(Path.Combine(EvidenceDirectory, "evidence.json"));

        var result = await RunCommandAsync(["validate", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path,
            "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output")]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "evidence.json",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsUnsafeTrustedRunUrl()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""");
        await File.WriteAllTextAsync(
            Path.Combine(EvidenceDirectory, "diagnostics/run.json"),
            """{"id":123,"html_url":"https://github.com/microsoft\n@reviewers/aspire/actions/runs/123"}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "GitHub run URL is invalid",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        """{"run_id":123,"run_scope":"main","verdict":"main-repository-breakage","pr":42,"failed_jobs":[],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"main"}""",
        "[]",
        "::error::The evidence scope, event, branch, PR, and main context do not agree.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},"failed_jobs":[{"id":456,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        """[{"id":123,"name":"Tests"}]""",
        "::error::Analysis failed-job IDs do not match the trusted failed jobs")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        """[{"id":123,"name":"Tests"}]""",
        "::error::Failed-job classifications and persisted cause types do not match")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":999},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        """[{"id":123,"name":"Tests"}]""",
        "::error::Cannot decode")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
        """[{"id":123,"name":"Tests"}]""",
        "::error::Cannot decode")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42,43"}""",
        """[{"id":123,"name":"Tests"}]""",
        "canonical positive 64-bit decimal text")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsUntrustedAssociations(
        string analysis,
        string runContext,
        string trustedFailedJobs,
        string expectedError)
    {
        await WriteValidationFixtureAsync(analysis, runContext, trustedFailedJobs);
        var input = System.Text.Json.Nodes.JsonNode.Parse(analysis)!;
        var context = System.Text.Json.Nodes.JsonNode.Parse(runContext)!;
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var facts = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(evidence))!;
        var decisions = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        if (context["pr_numbers"]?.GetValue<string>().Contains(',') == true)
        {
            facts["subject_pr"] = new System.Text.Json.Nodes.JsonObject { ["number"] = "42,43", ["metadata"] = null };
        }
        else if (input["run_scope"]!.GetValue<string>() == "main")
        {
            facts["subject_pr"] = new System.Text.Json.Nodes.JsonObject { ["number"] = "42", ["metadata"] = null };
        }
        else if (input["pr"] is System.Text.Json.Nodes.JsonObject pr && (pr["number"] is null || pr["number"]!.GetValue<int>() != 42))
        {
            decisions["subject_pr"] = pr.DeepClone();
        }
        var result = await RunStrictValidationAsync(facts.ToJsonString(), decisions.ToJsonString());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedError, result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"causes":["nuget-timeout"]}""",
        "'failed_tests' must be an array.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":{},"causes":["nuget-timeout"]}""",
        "'failed_tests' must be an array.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":["not-an-object"],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 must be a JSON object.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":123,"classification":"flaky","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 'stack_trace' must be a string of at most 2000 characters when provided.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"maybe","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 'classification' must be 'flaky' or 'code-issue'.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":123,"job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 must have a nonempty string 'name'.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":{},"error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 must have a nonempty string 'job' of at most 500 characters.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":[],"stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 'error' must be a string of at most 1000 characters.")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":false}],"causes":["nuget-timeout"]}""",
        "failed_tests entry 1 'reason' must be displayable text of at most 500 characters.")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMalformedFailedTests(string analysis, string diagnostic)
    {
        await WriteGroupedFixtureAsync();
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var facts = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(evidence))!;
        var decisions = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        var input = System.Text.Json.Nodes.JsonNode.Parse(analysis)!;
        if (!input.AsObject().ContainsKey("failed_tests"))
        {
            decisions.AsObject().Remove("tests");
        }
        else if (input["failed_tests"] is not System.Text.Json.Nodes.JsonArray tests)
        {
            decisions["tests"] = input["failed_tests"]!.DeepClone();
        }
        else if (tests[0] is not System.Text.Json.Nodes.JsonObject oldTest)
        {
            decisions["tests"] = tests.DeepClone();
        }
        else
        {
            var decision = decisions["tests"]![0]!;
            var collected = facts["test_evidence"]!["failures"]![0]!;
            foreach (var (field, value) in oldTest)
            {
                if (field is "classification" or "reason")
                {
                    decision[field] = value?.DeepClone();
                }
                else if (field is "error" or "stack_trace")
                {
                    collected["diagnostics"]![field] = value?.DeepClone();
                }
                else if (field == "name")
                {
                    collected["name"] = value?.DeepClone();
                }
                else if (field == "job" && value?.GetValueKind() != JsonValueKind.String)
                {
                    collected["job_id"] = value?.DeepClone();
                }
            }
        }
        var result = await RunStrictValidationAsync(facts.ToJsonString(), decisions.ToJsonString());
        Assert.True(result.ExitCode == 1, diagnostic + "\n" + result.Output);
        Assert.Contains("Cannot decode", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorSanitizesAndBoundsPublishedDiagnosticText()
    {
        var analysis = JsonSerializer.Serialize(new
        {
            run_id = 123,
            run_scope = "pull-request",
            verdict = "code-issue",
            pr = new { number = 42 },
            failed_jobs = new[]
            {
                new
                {
                    id = 123,
                    classification = "code-issue",
                    reason = "Job\r\n[link](https://evil.example)\u202E" + new string('j', count: 600),
                },
            },
            failed_tests = new[]
            {
                new
                {
                    name = "Tests.Flaky\n![image](https://evil.example/image.png)" + new string('n', count: 600),
                    job = "Tests",
                    error = "Failure\u001b[31m\r\n# heading\n```" + new string('e', count: 1100),
                    stack_trace = "frame\r\n@reviewers\u00AD" + new string('s', count: 2100),
                    classification = "code-issue",
                    reason = "Deterministic\r\n[details](https://evil.example)" + new string('r', count: 600),
                },
            },
            causes = Array.Empty<string>(),
        });
        await WriteValidationFixtureAsync(
            analysis,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        using var sanitized = JsonDocument.Parse(AnalyzeCiFailure.CiFailureJson.Serialize(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Report));
        var failedJob = sanitized.RootElement.GetProperty("failed_jobs")[0];
        Assert.Equal(500, failedJob.GetProperty("reason").GetString()!.Length);
        Assert.StartsWith("Job [link](https://evil.example)", failedJob.GetProperty("reason").GetString(), StringComparison.Ordinal);
        var failedTest = sanitized.RootElement.GetProperty("failed_tests")[0];
        Assert.Equal(500, failedTest.GetProperty("display_name").GetString()!.Length);
        Assert.StartsWith("Tests.Flaky ![image](https://evil.example/image.png)", failedTest.GetProperty("display_name").GetString(), StringComparison.Ordinal);
        Assert.Equal(1000, failedTest.GetProperty("error").GetString()!.Length);
        Assert.StartsWith("Failure\n# heading\n```", failedTest.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(2000, failedTest.GetProperty("stack_trace").GetString()!.Length);
        Assert.StartsWith("frame\n@reviewers", failedTest.GetProperty("stack_trace").GetString(), StringComparison.Ordinal);
        Assert.Equal(500, failedTest.GetProperty("reason").GetString()!.Length);
        Assert.StartsWith("Deterministic [details](https://evil.example)", failedTest.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task InfrastructureOnlyCausesCannotCoverFlakyTestEvidence()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Failed-job classifications and persisted cause types do not match",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task FlakyCauseWithoutFlakyObservationsCannotCoverItsJob()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Deterministic","job":"Tests","error":"boom","stack_trace":"","classification":"code-issue","reason":"Deterministic"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky test","error_pattern":"Tests.Deterministic","job_ids":[123]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Every cause job must contain a referenced test observation",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        "nuget-timeout.json",
        """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":null,"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        "nuget-timeout.json",
        """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":null,"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
        "nuget-timeout.json",
        """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"main","verdict":"main-repository-breakage","pr":null,"failed_jobs":[{"id":123,"classification":"main-repository-breakage"}],"failed_tests":[],"causes":["main-build-break"]}""",
        """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
        "main-build-break.json",
        """{"id":"main-build-break","type":"main-repository-breakage","title":"Main build break","error_pattern":"Compilation failed","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        "flaky-failure.json",
        """{"id":"flaky-failure","type":"flaky-test","title":"Flaky test","test_name":"Tests.Flaky","error_pattern":"Tests.Flaky","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":null,"classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        "flaky-failure.json",
        """{"id":"flaky-failure","type":"flaky-test","title":"Flaky test","test_name":"Tests.Flaky","error_pattern":"Tests.Flaky","job_ids":[123]}""")]
    [InlineData(
        """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
        """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
        "flaky-failure.json",
        """{"id":"flaky-failure","type":"flaky-test","title":"Flaky test","test_name":"Tests.Flaky","error_pattern":"Tests.Flaky","job_ids":[123]}""")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsValidResults(
        string analysis,
        string runContext,
        string causeFileName,
        string cause)
    {
        await WriteValidationFixtureAsync(
            analysis,
            runContext,
            """[{"id":123,"name":"Tests"}]""",
            causeFileName,
            cause);

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsCauseWithoutJobIds()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out"}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "Each cause must reference unique collected job IDs and test references, with at least one job.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("title", "   ")]
    [InlineData("error_pattern", "  ")]
    [InlineData("test_name", "Tests.Infrastructure")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsInvalidInfrastructureCauseFields(string field, string value)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            $$"""{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123],"{{field}}":"{{value}}"}""");

        CommandResult result;
        if (field == "test_name")
        {
            var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
            var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
            node["causes"]![0]!["definition"]!["test_name"] = value;
            result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), node.ToJsonString());
        }
        else
        {
            result = await RunValidationScriptAsync("");
        }

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            field == "test_name" ? "Cannot decode" : "A new cause needs a visible title",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("title", 239)]
    [InlineData("error_pattern", 501)]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsOversizedCauseText(string field, int length)
    {
        var cause = new Dictionary<string, object?>
        {
            ["id"] = "nuget-timeout",
            ["type"] = "infra-failure",
            ["title"] = "NuGet timeout",
            ["error_pattern"] = "Request timed out",
            ["job_ids"] = new[] { 123 },
        };
        cause[field] = new string('x', length);
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            JsonSerializer.Serialize(cause));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "A new cause needs a visible title of at most 238 characters and an error pattern of at most 500 characters.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("title", "Line one\nLine two", "Line one Line two")]
    [InlineData("error_pattern", "Failure\u001b[31m", "Failure")]
    [InlineData("title", "Visual\u202Espoof", "Visualspoof")]
    [InlineData("title", "Soft\u00ADhyphen", "Softhyphen")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorSanitizesUnsafeCauseText(string field, string value, string expected)
    {
        var analysisTestName = field == "test_name" ? expected : "Tests.Flaky";
        var cause = new Dictionary<string, object?>
        {
            ["id"] = "flaky-failure",
            ["type"] = "flaky-test",
            ["title"] = "Flaky failure",
            ["test_name"] = "Tests.Flaky",
            ["error_pattern"] = "Failure",
            ["job_ids"] = new[] { 123 },
        };
        cause[field] = value;
        await WriteValidationFixtureAsync(
            $$"""{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"{{analysisTestName}}","job":"Tests","error":"Failure","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            JsonSerializer.Serialize(cause));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        using var sanitizedCause = JsonDocument.Parse(AnalyzeCiFailure.CiFailureJson.Serialize(
            Assert.Single(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Causes).Definition));
        Assert.Equal(expected, sanitizedCause.RootElement.GetProperty(field).GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task NewCauseDefinitionsRejectLegacyScalarTestNames()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"flaky-test"}],"failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"Failure","stack_trace":"","classification":"flaky","reason":"Intermittent"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            JsonSerializer.Serialize(new
            {
                id = "flaky-failure",
                type = "flaky-test",
                title = "Flaky failure",
                test_name = new string('x', count: 501),
                error_pattern = "Failure",
                job_ids = new[] { 123 },
            }));

        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        node["causes"]![0]!["definition"]!["test_name"] = new string('x', count: 501);
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), node.ToJsonString());
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Cannot decode", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsBoundedFieldsWhenPriorPatternExceedsCurrentLimit()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"Injected title","error_pattern":"Injected pattern","job_ids":[123]}""");
        var priorCausesDirectory = Directory.CreateDirectory(
            Path.Combine(EvidenceDirectory, "history/causes")).FullName;
        var legacyPattern = new string('x', count: 595);
        await File.WriteAllTextAsync(
            Path.Combine(priorCausesDirectory, "nuget-timeout.json"),
            JsonSerializer.Serialize(new
            {
                id = "nuget-timeout",
                type = "infra-failure",
                title = "Stored title",
                error_pattern = legacyPattern,
            }));

        var causePath = Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "nuget-timeout.json");
        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
        using var cause = JsonDocument.Parse(await File.ReadAllTextAsync(causePath));
        Assert.Equal("Injected title", cause.RootElement.GetProperty("title").GetString());
        Assert.Equal("Injected pattern", cause.RootElement.GetProperty("error_pattern").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsUnknownCauseJobId()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[999]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Each cause must reference unique collected job IDs and test references, with at least one job.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsEmptyFailedTestJobThatCouldMaskUnknownCauseJobId()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"mixed","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[{"name":"Tests.Flaky","job":"","classification":"flaky","reason":"Known intermittent failure","error":"Failed","stack_trace":""}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "flaky-failure.json",
            """{"id":"flaky-failure","type":"flaky-test","title":"Flaky failure","error_pattern":"Failed","test_name":"Tests.Flaky","job_ids":[999]}""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Each test failure needs an opaque reference, a collected job, all diagnostic strings, and at least one valid result source.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"00123\"]")]
    [InlineData("[\"123\",\"123\"]")]
    [InlineData("[0]")]
    [InlineData("[1.5]")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMalformedCauseJobIds(string jobIds)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"transient-infra","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"transient-infra"}],"failed_tests":[],"causes":["nuget-timeout"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Tests"}]""",
            "nuget-timeout.json",
            """{"id":"nuget-timeout","type":"infra-failure","title":"NuGet timeout","error_pattern":"Request timed out","job_ids":[123]}""");
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var node = System.Text.Json.Nodes.JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        node["causes"]![0]!["job_ids"] = System.Text.Json.Nodes.JsonNode.Parse(jobIds);
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), node.ToJsonString());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFlakyVerdictWithoutInfraCause()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"},{"id":2,"classification":"transient-infra"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"},{"id":2,"name":"Build"}]""",
            new Dictionary<string, string>
            {
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 1),
            });

        await AssertValidationRejectsMismatchedCausePresenceAsync();
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsCauseWithoutMatchingJob()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["flaky-failure","infra-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"}]""",
            new Dictionary<string, string>
            {
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 1),
                ["infra-failure.json"] = CreateCause("infra-failure", "infra-failure", jobId: 1),
            });

        await AssertValidationRejectsIncompatibleCauseJobAsync();
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsMainMixedVerdictMissingTransientCauseType()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"main","verdict":"mixed","pr":null,
             "failed_jobs":[
               {"id":1,"classification":"main-repository-breakage"},
               {"id":2,"classification":"flaky-test"},
               {"id":3,"classification":"transient-infra"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["main-failure","flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":1,"name":"Build"},{"id":2,"name":"Tests"},{"id":3,"name":"Setup"}]""",
            new Dictionary<string, string>
            {
                ["main-failure.json"] = CreateCause("main-failure", "main-repository-breakage", jobId: 1),
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 2),
            });

        await AssertValidationRejectsMismatchedCausePresenceAsync();
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsPullRequestMixedVerdictWithWrongTransientCauseType()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"mixed","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"code-issue"},{"id":2,"classification":"transient-infra"}],
             "failed_tests":[],
             "causes":["flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Build"},{"id":2,"name":"Setup"}]""",
            new Dictionary<string, string>
            {
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 2),
            });

        await AssertValidationRejectsIncompatibleCauseJobAsync();
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFlakyCauseForTransientInfraJobWithMatchingTestName()
    {
        // A flaky-test verdict permits a transient-infra job alongside the flaky-test job (both
        // count as "transient"). A flaky test sharing the transient-infra job's name must not
        // let a flaky-test cause cover that job: the cause contract only allows this
        // cross-reference for code-issue and main-repository-breakage jobs, never transient-infra.
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"flaky-test","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"flaky-test"},{"id":2,"classification":"transient-infra"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Setup","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"},{"id":2,"name":"Setup"}]""",
            new Dictionary<string, string>
            {
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 1, 2),
            });

        await AssertValidationRejectsIncompatibleCauseJobAsync();
    }

    [Theory]
    [InlineData("pull-request", "transient-infra", "infra-failure")]
    [InlineData("pull-request", "flaky-test", "flaky-test")]
    [InlineData("main", "main-repository-breakage", "main-repository-breakage")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorRejectsFailedJobWithoutMatchingCause(
        string runScope,
        string classification,
        string causeType)
    {
        var isMain = runScope == "main";
        var causeId = $"{causeType}-cause";
        var pr = isMain ? "null" : """{"number":42}""";
        await WriteValidationFixtureAsync(
            $$"""
            {"run_id":123,"run_scope":"{{runScope}}","verdict":"{{classification}}","pr":{{pr}},
             "failed_jobs":[
               {"id":1,"classification":"{{classification}}"},
               {"id":2,"classification":"{{classification}}"}],
             "failed_tests":[],
             "causes":["{{causeId}}"]}
            """,
            $$"""{"run_id":123,"run_scope":"{{runScope}}","pr_numbers":"{{(isMain ? "" : "42")}}"}""",
            """[{"id":1,"name":"Setup"},{"id":2,"name":"Build"}]""",
            $"{causeId}.json",
            CreateCause(causeId, causeType, jobId: 1));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Every transient, flaky, and main-breakage failed job must be covered by a matching cause",
            result.Output,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("pull-request")]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsMixedVerdictWithMatchingCauseTypes(string runScope)
    {
        var isMain = runScope == "main";
        var analysis = isMain
            ? """
              {"run_id":123,"run_scope":"main","verdict":"mixed","pr":null,
               "failed_jobs":[
                 {"id":1,"classification":"main-repository-breakage"},
                 {"id":2,"classification":"flaky-test"},
                 {"id":3,"classification":"transient-infra"}],
               "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
               "causes":["main-failure","flaky-failure","infra-failure"]}
              """
            : """
              {"run_id":123,"run_scope":"pull-request","verdict":"mixed","pr":{"number":42},
               "failed_jobs":[
                 {"id":1,"classification":"code-issue"},
                 {"id":2,"classification":"flaky-test"},
                 {"id":3,"classification":"transient-infra"}],
               "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
               "causes":["flaky-failure","infra-failure"]}
              """;
        var causes = new Dictionary<string, string>
        {
            ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 2),
            ["infra-failure.json"] = CreateCause("infra-failure", "infra-failure", jobId: 3),
        };
        if (isMain)
        {
            causes["main-failure.json"] = CreateCause("main-failure", "main-repository-breakage", jobId: 1);
        }

        await WriteValidationFixtureAsync(
            analysis,
            $$"""{"run_id":123,"run_scope":"{{runScope}}","pr_numbers":"{{(isMain ? "" : "42")}}"}""",
            """[{"id":1,"name":"Build"},{"id":2,"name":"Tests"},{"id":3,"name":"Setup"}]""",
            causes);

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsPullRequestMixedVerdictWithinOneJob()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"mixed","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"code-issue"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"}]""",
            new Dictionary<string, string>
            {
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 1),
            });

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task PullRequestDeterministicJobWithFlakyEvidenceNeedsAFlakyCause()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":{"number":42},
             "failed_jobs":[{"id":1,"classification":"code-issue"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":[]}
            """,
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":1,"name":"Tests"}]""");

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Failed-job classifications and persisted cause types do not match",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task AnalysisValidatorAcceptsMainMixedVerdictWithinOneJob()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"main","verdict":"mixed","pr":null,
             "failed_jobs":[{"id":1,"classification":"main-repository-breakage"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["main-failure","flaky-failure"]}
            """,
            """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":1,"name":"Tests"}]""",
            new Dictionary<string, string>
            {
                ["main-failure.json"] = CreateCause("main-failure", "main-repository-breakage", jobId: 1),
                ["flaky-failure.json"] = CreateCause("flaky-failure", "flaky-test", jobId: 1),
            });

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task MainBreakageWithFlakyEvidenceNeedsBothCauseTypes()
    {
        await WriteValidationFixtureAsync(
            """
            {"run_id":123,"run_scope":"main","verdict":"main-repository-breakage","pr":null,
             "failed_jobs":[{"id":1,"classification":"main-repository-breakage"}],
             "failed_tests":[{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"","classification":"flaky","reason":"Intermittent"}],
             "causes":["main-failure"]}
            """,
            """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":1,"name":"Tests"}]""",
            "main-failure.json",
            CreateCause("main-failure", "main-repository-breakage", jobId: 1));

        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Failed-job classifications and persisted cause types do not match",
            result.Output,
            StringComparison.Ordinal);
    }
}
