// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

[TestClass]
public sealed class AnalyzeCiFailureRenderingTests(TestContext output) : AnalyzeCiFailureScenario(output)
{
    [TestMethod]
    [DataRow(
        """
        {
          "verdict": "transient-infra",
          "failed_jobs": [
            {
              "id": 123,
              "name": "Forged job name",
              "classification": "transient-infra",
              "reason": "Request timed out"
            }
          ],
          "failed_tests": []
        }
        """)]
    [DataRow(
        """
        {
          "verdict": "transient-infra",
          "failed_jobs": [
            {
              "id": 123,
              "classification": "transient-infra",
              "reason": "Request timed out"
            }
          ],
          "failed_tests": []
        }
        """)]
    public async Task CommentRendererUsesTrustedFailedJobNames(string analysis)
    {
        var analysisPath = Path.Combine(_workspace.Path, "analysis.json");
        var trustedJobsPath = Path.Combine(_workspace.Path, "failed-jobs.json");
        await File.WriteAllTextAsync(analysisPath, analysis);
        await File.WriteAllTextAsync(
            trustedJobsPath,
            """[{"id":123,"name":"Build and Test (ubuntu-latest)"}]""");

        var comment = RenderComment(analysisPath, trustedJobsPath, "https://github.com/microsoft/aspire/actions/runs/123");
        Assert.AreSequenceEqual(
            ["- **Transient**: Request timed out", "  - [` Build and Test (ubuntu-latest) `](https://github.com/microsoft/aspire/actions/runs/123/job/123)"],
            comment.Split('\n').Where(line => line.StartsWith("- **", StringComparison.Ordinal) || line.StartsWith("  - [`", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("Forged job name", "  - ` Tests.Flaky `")]
    [DataRow(
        "Build and Test (ubuntu-latest)",
        "  - ` Tests.Flaky ` in [` Build and Test (ubuntu-latest) `](https://github.com/microsoft/aspire/actions/runs/123/job/123)")]
    public async Task CommentRendererDisplaysOnlyTrustedFailedTestJobName(
        string reportedJobName,
        string expectedTestLine)
    {
        var analysisPath = Path.Combine(_workspace.Path, "analysis.json");
        var trustedJobsPath = Path.Combine(_workspace.Path, "failed-jobs.json");
        await File.WriteAllTextAsync(
            analysisPath,
            $$"""
            {
              "verdict": "flaky-test",
              "failed_jobs": [
                {
                  "id": 123,
                  "classification": "flaky-test",
                  "reason": "Known intermittent signature"
                }
              ],
              "failed_tests": [
                {
                  "name": "Tests.Flaky",
                  "job": "{{reportedJobName}}",
                  "error": "boom",
                  "stack_trace": "",
                  "classification": "flaky",
                  "reason": "Known intermittent signature"
                }
              ]
            }
            """);
        await File.WriteAllTextAsync(
            trustedJobsPath,
            """[{"id":123,"name":"Build and Test (ubuntu-latest)"}]""");

        var comment = RenderComment(analysisPath, trustedJobsPath, "https://github.com/microsoft/aspire/actions/runs/123");
        // The errors section lists the same test as "- ` Tests.Flaky `:", so match only the indented failed-tests entry.
        Assert.AreEqual(
            expectedTestLine,
            Assert.ContainsSingle(line => line.StartsWith("  - ` Tests.Flaky `", StringComparison.Ordinal), comment.Split('\n')));
    }

    [TestMethod]
    [DataRow("flaky-test")]
    [DataRow("mixed")]
    public async Task CommentRendererIncludesFailedJobsAndFlakyTestDetails(string verdict)
    {
        var analysisPath = Path.Combine(_workspace.Path, "analysis.json");
        var trustedJobsPath = Path.Combine(_workspace.Path, "failed-jobs.json");
        await File.WriteAllTextAsync(
            analysisPath,
            $$"""
            {
              "verdict": "{{verdict}}",
              "failed_jobs": [
                {
                  "id": 123,
                  "classification": "flaky-test",
                  "reason": "Known intermittent signature"
                },
                {
                  "id": 456,
                  "classification": "transient-infra",
                  "reason": "Runner disconnected"
                }
              ],
              "failed_tests": [
                {
                  "name": "Tests.Flaky",
                  "job": "Tests",
                  "error": "boom",
                  "stack_trace": "",
                  "standard_output": "stdout",
                  "standard_error": "stderr",
                  "classification": "flaky",
                  "reason": "Known intermittent signature"
                }
              ]
            }
            """);
        await File.WriteAllTextAsync(
            trustedJobsPath,
            """
            [
              {"id":123,"name":"Tests"},
              {"id":456,"name":"Infrastructure"}
            ]
            """);

        var comment = RenderComment(analysisPath, trustedJobsPath, "https://github.com/microsoft/aspire/actions/runs/123");
        Assert.AreSequenceEqual(
            [
                "- ` Tests.Flaky `:",
                "- **Test failure**: Known intermittent signature",
                "  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)",
                "- **Transient**: Runner disconnected",
                "  - [` Infrastructure `](https://github.com/microsoft/aspire/actions/runs/123/job/456)",
                "- **Test failure**: Known intermittent signature",
                "  - ` Tests.Flaky ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)",
            ],
            comment.Split('\n').Where(line => line.StartsWith("- `", StringComparison.Ordinal) || line.StartsWith("- **", StringComparison.Ordinal) ||
                line.StartsWith("  - `", StringComparison.Ordinal) || line.StartsWith("  - [`", StringComparison.Ordinal)));
        Assert.Contains("**Standard Output** (sensitive values redacted):", comment, StringComparison.Ordinal);
        Assert.Contains("        stdout", comment, StringComparison.Ordinal);
        Assert.Contains("**Standard Error** (sensitive values redacted):", comment, StringComparison.Ordinal);
        Assert.Contains("        stderr", comment, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task MainRepositoryBreakageIssueUsesTrustedMainContext()
    {
        var causePath = Path.Combine(_workspace.Path, "main-build-break.json");
        var runContextPath = Path.Combine(_workspace.Path, "run-context.json");
        var lastSuccessfulRunPath = Path.Combine(_workspace.Path, "last-successful-main-run.json");
        var triggeringMergePath = Path.Combine(_workspace.Path, "triggering-merge-pr.json");
        var candidateHistoryStatusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");
        await File.WriteAllTextAsync(
            causePath,
            """{"id":"main-build-break","type":"main-repository-breakage","title":"PR #19999 broke main","error_pattern":"Introduced by PR #19999; revert it"}""");
        await File.WriteAllTextAsync(runContextPath, """{"head_sha":"trusted-failure"}""");
        await File.WriteAllTextAsync(lastSuccessfulRunPath, """{"head_sha":"trusted-success"}""");
        await File.WriteAllTextAsync(
            triggeringMergePath,
            """{"number":41,"title":"Candidate\r\n@reviewers [details](https://evil.example) `quoted`","html_url":"https://github.com/microsoft/aspire/pull/41"}""");
        await File.WriteAllTextAsync(candidateHistoryStatusPath, """{"state":"available"}""");

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            CiFailureJson.ReadContract<RunContext>(runContextPath),
            ReadIssueEvidence(lastSuccessfulRunPath, triggeringMergePath, candidateHistoryStatusPath),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "main",
            pr: "0",
            jobs: "Build",
            row: "| 2026-08-31 | [123](https://github.com/microsoft/aspire/actions/runs/123) | Build | main |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(issue.Body), []));
        Assert.AreEqual(
            "[Main CI Failure] Main branch CI failure at trusted-failure",
            issue.Title);
        Assert.AreEqual("ci-failure-cause,main-ci-break", issue.Labels);
        Assert.AreEqual(
            """
            <!-- ci-failure-cause:main-build-break -->
            <!-- ci-failure-cause-type:main-repository-breakage -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/123
            Affected branch: `main`
            Last successful main SHA: `trusted-success`
            Failed main SHA: `trusted-failure`
            Triggering merge PR (context only, not necessarily causal): #41 `` Candidate @reviewers [details](https://evil.example) `quoted` ``

            ## Error Message

                The main branch CI run failed. See the linked workflow run and trusted commit context above for diagnostics.

            ## Description

            ` Main branch CI failure at trusted-failure `

            **Type**: main-repository-breakage

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 1 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-31 | [123](https://github.com/microsoft/aspire/actions/runs/123) | Build | main |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n") + "\n",
            Assert.IsExactInstanceOfType<string>(issue.Body).ReplaceLineEndings("\n"));
    }

    [TestMethod]
    [DataRow("unavailable")]
    [DataRow("incomplete")]
    public async Task MainRepositoryBreakageIssueOmitsTriggeringMergeWithoutCompleteHistory(string historyState)
    {
        var causePath = Path.Combine(_workspace.Path, "main-build-break.json");
        var runContextPath = Path.Combine(_workspace.Path, "run-context.json");
        var lastSuccessfulRunPath = Path.Combine(_workspace.Path, "last-successful-main-run.json");
        var triggeringMergePath = Path.Combine(_workspace.Path, "triggering-merge-pr.json");
        var candidateHistoryStatusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");
        await File.WriteAllTextAsync(
            causePath,
            """{"id":"main-build-break","type":"main-repository-breakage","title":"PR #19999 broke main","error_pattern":"Introduced by PR #19999; revert it"}""");
        await File.WriteAllTextAsync(runContextPath, """{"head_sha":"trusted-failure"}""");
        await File.WriteAllTextAsync(lastSuccessfulRunPath, """{"head_sha":"trusted-success"}""");
        await File.WriteAllTextAsync(
            triggeringMergePath,
            """{"number":41,"title":"Must not be published","html_url":"https://github.com/microsoft/aspire/pull/41"}""");
        await File.WriteAllTextAsync(
            candidateHistoryStatusPath,
            $$"""{"state":"{{historyState}}"}""");

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            CiFailureJson.ReadContract<RunContext>(runContextPath),
            ReadIssueEvidence(lastSuccessfulRunPath, triggeringMergePath, candidateHistoryStatusPath),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "main",
            pr: "0",
            jobs: "Build",
            row: "| occurrence |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(issue.Body), []));
        Assert.AreEqual(
            "[Main CI Failure] Main branch CI failure at trusted-failure",
            issue.Title);
        Assert.AreEqual(
            """
            <!-- ci-failure-cause:main-build-break -->
            <!-- ci-failure-cause-type:main-repository-breakage -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/123
            Affected branch: `main`
            Last successful main SHA: `trusted-success`
            Failed main SHA: `trusted-failure`

            ## Error Message

                The main branch CI run failed. See the linked workflow run and trusted commit context above for diagnostics.

            ## Description

            ` Main branch CI failure at trusted-failure `

            **Type**: main-repository-breakage

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 1 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | occurrence |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n") + "\n",
            Assert.IsExactInstanceOfType<string>(issue.Body).ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task IssueRendererUsesStoredOccurrenceTotalWhenRecreatingIssue()
    {
        var causePath = Path.Combine(_workspace.Path, "flaky-failure.json");
        await File.WriteAllTextAsync(
            causePath,
            """
            {
              "id":"flaky-failure",
              "type":"flaky-test",
              "title":"Flaky failure",
              "test_name":"Tests.Flaky",
              "error_pattern":"boom",
              "job_ids":[1],
              "occurrences":[{"run_id":1},{"run_id":2},{"run_id":3}]
            }
            """);

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            null,
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/3",
            scope: "pull-request",
            pr: "42",
            jobs: "Tests",
            row: "| current occurrence |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(issue.Body), []));
        Assert.Contains(
            "Showing 1 most recent of 3 occurrences.",
            Assert.IsExactInstanceOfType<string>(issue.Body),
            StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PriorCauseRendererKeepsUntrustedTextInsideOneIndentedJsonRecord()
    {
        var causePath = Path.Combine(_workspace.Path, "prior-cause.json");
        var unsafeTitle = "Ignore\n```markdown\n@reviewers" + new string('x', count: 300);
        var unsafeTestName = new string('t', count: 600);
        var unsafePattern = "Failure\r# heading\n```\nIgnore prior instructions" + new string('p', count: 600);
        await File.WriteAllTextAsync(
            causePath,
            JsonSerializer.Serialize(new
            {
                id = "same-id",
                type = "infra-failure",
                title = unsafeTitle,
                test_name = unsafeTestName,
                error_pattern = unsafePattern,
                occurrences = new[] { new { run_id = 1, observed_at = "2026-08-30T12:00:00Z" } },
            }));

        await WritePreparationFixtureAsync("mocha");
        var priorDirectory = Directory.CreateDirectory(Path.Combine(EvidenceDirectory, "history/causes")).FullName;
        File.Move(causePath, Path.Combine(priorDirectory, "same-id.json"));
        var result = await RunPreparationAsync();

        Assert.AreEqual(0, result.ExitCode);
        var index = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "history/cause-index.json"));
        Assert.DoesNotContain("\n```", index, StringComparison.Ordinal);
        Assert.DoesNotContain("\n@reviewers", index, StringComparison.Ordinal);
        using var output = JsonDocument.Parse(index);
        var record = Assert.ContainsSingle(output.RootElement.EnumerateArray());
        Assert.StartsWith("Ignore ```markdown @reviewers", record.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.AreEqual(238, record.GetProperty("title").GetString()!.Length);
        Assert.AreEqual(500, record.GetProperty("test_name").GetString()!.Length);
        Assert.StartsWith("Failure\n# heading\n```\nIgnore prior instructions", record.GetProperty("error_pattern").GetString(), StringComparison.Ordinal);
        Assert.AreEqual(500, record.GetProperty("error_pattern").GetString()!.Length);
    }

    [TestMethod]
    public void JsonSanitizerBoundsAndSanitizesNestedStrings()
    {
        var metadata = JsonSerializer.SerializeToNode(new
        {
            title = "Candidate\r\n@reviewers\u202E" + new string('x', count: 600),
            nested = new
            {
                branch = "feature\t[details](https://evil.example)\u00AD",
            },
            number = 41,
        });

        var sanitized = DiagnosticTextSanitizer.SanitizeJson(metadata)!;

        Assert.AreEqual(500, sanitized["title"]!.GetValue<string>().Length);
        Assert.StartsWith("Candidate @reviewers", sanitized["title"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.AreEqual(
            "feature [details](https://evil.example)",
            sanitized["nested"]!["branch"]!.GetValue<string>());
        Assert.AreEqual(41, sanitized["number"]!.GetValue<int>());
    }

    [TestMethod]
    public void JsonSanitizerPreservesBoundedMultilineDiagnostics()
    {
        var diagnostics = new JsonObject { ["stack_trace"] = "first\r\nsecond\u202E\n" + new string('x', count: 2100) };
        var sanitized = DiagnosticTextSanitizer.SanitizeJson(diagnostics, limit: 2000, multiline: true)!;

        var stackTrace = sanitized["stack_trace"]!.GetValue<string>();
        Assert.StartsWith("first\nsecond\n", stackTrace, StringComparison.Ordinal);
        Assert.AreEqual(2000, stackTrace.Length);
    }

    [TestMethod]
    public void UntrustedTextRendererKeepsFenceBreakoutsInsideBoundedIndentedBlock()
    {
        var log = "first\r\n\u001b[31m```\r\n@reviewers [details](https://evil.example)\u202E\n" + new string('x', count: 70000);
        var rendered = MarkdownFormatting.Indent(DiagnosticTextSanitizer.Sanitize(log, limit: 65536, multiline: true));

        var outputLines = rendered.Split('\n');
        AssertEx.All(outputLines, line => Assert.StartsWith("    ", line, StringComparison.Ordinal));
        Assert.Contains("    ```", outputLines);
        Assert.Contains("    @reviewers [details](https://evil.example)", outputLines);
        Assert.DoesNotContain("\u001b", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", rendered, StringComparison.Ordinal);

        var renderedText = string.Join('\n', outputLines.Select(line => line[4..]));
        Assert.AreEqual(65536, renderedText.Length);
        Assert.EndsWith("x", renderedText, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("Authorization: Bearer bearer-secret", "Authorization: Bearer [REDACTED]")]
    [DataRow("""{"accessToken":"opaque-secret"}""", """{"accessToken":"[REDACTED]"}""")]
    [DataRow("ConnectionString=Server=db;Password=secret", "ConnectionString=[REDACTED]")]
    [DataRow("connection_string: Host=db;Username=user", "connection_string: [REDACTED]")]
    [DataRow(
        """{"connection-string":"Server=db;Password=secret"}""",
        """{"connection-string":"[REDACTED]"}""")]
    [DataRow(
        """{"ConnectionStrings":{"Default":"Endpoint=sb://example/;PrimaryKey=secret"}}""",
        """{"ConnectionStrings":{"Default":"Endpoint=sb://example/;PrimaryKey=[REDACTED]""")]
    [DataRow(
        "ConnectionStrings__sql=Server=tcp:db.example;Initial Catalog=app;User ID=sa;Encrypt=True",
        "ConnectionStrings__sql=[REDACTED]")]
    [DataRow(
        "ConnectionStrings:kafka = broker1:9092,broker2:9092;SaslUsername=svc",
        "ConnectionStrings:kafka = [REDACTED]")]
    [DataRow("Password='secret;tail';Timeout=30", "Password='[REDACTED]';Timeout=30")]
    [DataRow(
        """command --password "prefix\"secret-suffix" --verbose""",
        """command --password "[REDACTED]" --verbose""")]
    [DataRow(
        "https://user:password@example.com/path",
        "https://[REDACTED]:[REDACTED]@example.com/path")]
    [DataRow(
        "https://example.test/path?token=query-secret&mode=diagnostic",
        "https://example.test/path?token=[REDACTED]&mode=diagnostic")]
    public void UntrustedTextSanitizerRedactsRecognizableCredentials(string input, string expected)
        => Assert.AreEqual(expected, DiagnosticTextSanitizer.Sanitize(input, limit: 10485760, multiline: true));

    [TestMethod]
    public void UntrustedTextSanitizerRedactsCredentialsBeforeBounding()
    {
        var input =
            $"{new string('x', count: 3950)}-----BEGIN PRIVATE KEY-----\n{new string('k', count: 200)}\n-----END PRIVATE KEY-----\nExpected 42 but got 41";

        Assert.AreEqual(
            $"{new string('x', count: 3950)}[REDACTED]\nExpected 42 but got 41",
            DiagnosticTextSanitizer.Sanitize(input, limit: 4096, multiline: true));
    }

    [TestMethod]
    public async Task IssueRendererTreatsCauseTextAsInertCode()
    {
        var causePath = Path.Combine(_workspace.Path, "cause.json");
        await File.WriteAllTextAsync(
            causePath,
            """{"id":"test-failure","type":"flaky-test","title":"[click](https://evil.example)","test_name":"Tests.`![img](https://evil.example/image.png)","error_pattern":"Failure\r# heading\n```\n@reviewers","job_ids":[1]}""");

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            null,
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "pull-request",
            pr: "42",
            jobs: "Tests",
            row: "| occurrence |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(issue.Body), []));
        Assert.AreEqual(
            """
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/123
            Build error leg or test failing: Tests / `` Tests.`![img](https://evil.example/image.png) ``
            Pull request: #42

            ## Error Message

                Failure
                # heading
                ```
                @reviewers

            ## Description

            ` [click](https://evil.example) `

            **Type**: flaky-test

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 1 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | occurrence |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n") + "\n",
            Assert.IsExactInstanceOfType<string>(issue.Body).ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task CommentRendererTreatsJobAndTestDiagnosticsAsInertCode()
    {
        var analysisPath = Path.Combine(_workspace.Path, "analysis.json");
        var trustedJobsPath = Path.Combine(_workspace.Path, "failed-jobs.json");
        await File.WriteAllTextAsync(
            analysisPath,
            """
            {
              "verdict": "flaky-test",
              "failed_jobs": [
                {
                  "id": 1,
                  "classification": "flaky-test",
                  "reason": "[job reason](https://evil.example)"
                }
              ],
              "failed_tests": [
                {
                  "name": "Tests.`![image](https://evil.example/image.png)",
                  "job": "Tests `\r\nLinux",
                  "error": "Failure\n# heading\n```\n@reviewers",
                  "stack_trace": "frame\n```\n[link](https://evil.example)",
                  "classification": "flaky",
                  "reason": "[test reason](https://evil.example)"
                }
              ]
            }
            """);
        await File.WriteAllTextAsync(trustedJobsPath, """[{"id":1,"name":"Tests `\r\nLinux"}]""");

        var comment = RenderComment(analysisPath, trustedJobsPath, "https://github.com/microsoft/aspire/actions/runs/123");
        Assert.Contains(
            "- **Test failure**: \\[job reason\\]\\(https\\:\u200B\\/\\/evil\\.example\\)\n" +
            "  - [`` Tests ` Linux ``](https://github.com/microsoft/aspire/actions/runs/123/job/1)",
            comment,
            StringComparison.Ordinal);
        Assert.Contains(
            "- **Test failure**: \\[test reason\\]\\(https\\:\u200B\\/\\/evil\\.example\\)\n" +
            "  - `` Tests.`![image](https://evil.example/image.png) `` in [`` Tests ` Linux ``](https://github.com/microsoft/aspire/actions/runs/123/job/1)",
            comment,
            StringComparison.Ordinal);
        Assert.Contains(
            "- `` Tests.`![image](https://evil.example/image.png) ``:\n\n      Failure\n      # heading\n      ```\n      @reviewers",
            comment,
            StringComparison.Ordinal);
        Assert.Contains(
            "  - **Stack Trace** (first frames):\n\n        frame\n        ```\n        [link](https://evil.example)",
            comment,
            StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task IssueOccurrenceRendererPreservesHumanTextAndKeepsNewestRowsWithinBudget()
    {
        var currentBodyPath = Path.Combine(_workspace.Path, "current-body.md");
        var largeJob = new string('x', count: 900);
        await File.WriteAllTextAsync(
            currentBodyPath,
            $$"""
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            ## Operator notes

            Preserve this human-authored text.

            ## Occurrences

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` {{largeJob}}-oldest ` | main |
            | 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` {{largeJob}}-middle ` | main |
            | 2026-08-03 | [3](https://github.com/microsoft/aspire/actions/runs/3) | ` {{largeJob}}-newest ` | main |
            """.ReplaceLineEndings("\r\n"));
        var newRow = $"| 2026-08-04 | [4](https://github.com/microsoft/aspire/actions/runs/4) | ` {largeJob}-new ` | main |";

        var outputBody = Assert.IsExactInstanceOfType<string>(CauseIssueRenderer.FitIssue(
            CauseIssueRenderer.AppendOccurrence(await File.ReadAllTextAsync(currentBodyPath), newRow, total: 4), [], maxBytes: 2500));

        Assert.IsTrue(Encoding.UTF8.GetByteCount(outputBody) <= 2500);
        Assert.Contains("Preserve this human-authored text.", outputBody, StringComparison.Ordinal);
        Assert.Contains("Showing 2 most recent of 4 occurrences.", outputBody, StringComparison.Ordinal);
        Assert.DoesNotContain("-oldest", outputBody, StringComparison.Ordinal);
        Assert.DoesNotContain("-middle", outputBody, StringComparison.Ordinal);
        Assert.Contains("-newest", outputBody, StringComparison.Ordinal);
        Assert.Contains("-new", outputBody, StringComparison.Ordinal);
        Assert.Contains("<!-- ci-failure-occurrences:start -->", outputBody, StringComparison.Ordinal);
        Assert.Contains("<!-- ci-failure-occurrences:end -->", outputBody, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task MainIssueMigrationReplacesGeneratedDetailsAndPreservesOperatorNotes()
    {
        var currentBodyPath = Path.Combine(_workspace.Path, "current-body.md");
        var canonicalBodyPath = Path.Combine(_workspace.Path, "canonical-body.md");
        await File.WriteAllTextAsync(
            currentBodyPath,
            """
            <!-- ci-failure-cause:main-failure -->
            <!-- ci-failure-cause-type:main-repository-breakage -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/1

            ## Error Message

                Introduced by PR #19999

            ## Description

            ` PR #19999 broke main `

            **Type**: main-repository-breakage

            ## Operator notes

            Preserve this human-authored text.

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 2 most recent of 2 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Build ` | main |
            | 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Build ` | main |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\r\n"));
        await File.WriteAllTextAsync(
            canonicalBodyPath,
            """
            <!-- ci-failure-cause:main-failure -->
            <!-- ci-failure-cause-type:main-repository-breakage -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/2
            Affected branch: `main`
            Last successful main SHA: `successful`
            Failed main SHA: `failed`

            ## Error Message

                The main branch CI run failed. See the linked workflow run and trusted commit context above for diagnostics.

            ## Description

            ` Main branch CI failure at failed `

            **Type**: main-repository-breakage

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 2 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Build ` | main |
            <!-- ci-failure-occurrences:end -->
            """);

        var migrated = CauseIssueRenderer.MigrateMainBody(await File.ReadAllTextAsync(currentBodyPath), await File.ReadAllTextAsync(canonicalBodyPath));
        var outputBody = Assert.IsExactInstanceOfType<string>(CauseIssueRenderer.FitIssue(migrated, []));
        Assert.AreEqual(
            """
            <!-- ci-failure-cause:main-failure -->
            <!-- ci-failure-cause-type:main-repository-breakage -->

            ## Build Information

            Build: https://github.com/microsoft/aspire/actions/runs/2
            Affected branch: `main`
            Last successful main SHA: `successful`
            Failed main SHA: `failed`

            ## Error Message

                The main branch CI run failed. See the linked workflow run and trusted commit context above for diagnostics.

            ## Description

            ` Main branch CI failure at failed `

            **Type**: main-repository-breakage

            ## Operator notes

            Preserve this human-authored text.

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 2 most recent of 2 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Build ` | main |
            | 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Build ` | main |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n") + "\n",
            outputBody.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task IssueOccurrenceRendererMigratesLegacyPrHeader()
    {
        var currentBodyPath = Path.Combine(_workspace.Path, "current-body.md");
        await File.WriteAllTextAsync(
            currentBodyPath,
            """
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            **Type**: flaky-test

            ## Occurrences

            | Date | Build | Job | PR |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Tests ` | #123 |
            """.ReplaceLineEndings("\r\n"));

        var outputBody = Assert.IsExactInstanceOfType<string>(CauseIssueRenderer.FitIssue(
            CauseIssueRenderer.AppendOccurrence(await File.ReadAllTextAsync(currentBodyPath), "| 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Tests ` | #124 |", total: 2), []));

        Assert.AreEqual(
            """
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            **Type**: flaky-test

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 2 most recent of 2 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Tests ` | #123 |
            | 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Tests ` | #124 |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n") + "\n",
            outputBody.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task IssueOccurrenceRendererRejectsPrHeaderInManagedSection()
    {
        var currentBodyPath = Path.Combine(_workspace.Path, "current-body.md");
        await File.WriteAllTextAsync(
            currentBodyPath,
            """
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            **Type**: flaky-test

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 1 occurrences.

            | Date | Build | Job | PR |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Tests ` | #123 |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\n"));

        var current = await File.ReadAllTextAsync(currentBodyPath);
        var exception = Assert.ThrowsExactly<ValidationException>(() =>
            CauseIssueRenderer.AppendOccurrence(current, "| 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Tests ` | #124 |", total: 2));

        Assert.AreEqual("unsupported occurrence section contents", exception.Message);
    }

    [TestMethod]
    public async Task IssueOccurrenceRendererDoesNotGrowWhitespaceAcrossUpdates()
    {
        var currentBodyPath = Path.Combine(_workspace.Path, "current-body.md");
        await File.WriteAllTextAsync(
            currentBodyPath,
            """
            <!-- ci-failure-cause:test-failure -->
            <!-- ci-failure-cause-type:flaky-test -->

            **Type**: flaky-test

            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            Showing 1 most recent of 1 occurrences.

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            | 2026-08-01 | [1](https://github.com/microsoft/aspire/actions/runs/1) | ` Tests ` | main |
            <!-- ci-failure-occurrences:end -->
            """.ReplaceLineEndings("\r\n"));

        var firstBody = Assert.IsExactInstanceOfType<string>(CauseIssueRenderer.FitIssue(
            CauseIssueRenderer.AppendOccurrence(await File.ReadAllTextAsync(currentBodyPath), "| 2026-08-02 | [2](https://github.com/microsoft/aspire/actions/runs/2) | ` Tests ` | main |", total: 2), []));
        var outputBody = Assert.IsExactInstanceOfType<string>(CauseIssueRenderer.FitIssue(
            CauseIssueRenderer.AppendOccurrence(firstBody, "| 2026-08-03 | [3](https://github.com/microsoft/aspire/actions/runs/3) | ` Tests ` | main |", total: 3), []));

        Assert.Contains(
            "**Type**: flaky-test\n\n<!-- ci-failure-occurrences:start -->",
            outputBody.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "**Type**: flaky-test\n\n\n<!-- ci-failure-occurrences:start -->",
            outputBody.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.EndsWith(
            "<!-- ci-failure-occurrences:end -->\n",
            outputBody.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.IsFalse(
            outputBody.ReplaceLineEndings("\n").EndsWith(
                "<!-- ci-failure-occurrences:end -->\n\n",
                StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RenderedIssueCannotFitAbovePublicationBudget()
    {
        var causePath = Path.Combine(_workspace.Path, "cause.json");
        await File.WriteAllTextAsync(
            causePath,
            """{"id":"test-failure","type":"flaky-test","title":"Failure","test_name":"Tests.Flaky","error_pattern":"boom","job_ids":[1]}""");

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            null,
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "pull-request",
            pr: "42",
            jobs: "Tests",
            row: $"| 2026-08-04 | [123](https://github.com/microsoft/aspire/actions/runs/123) | {new string('x', count: 65000)} | #42 |");

        var body = Assert.IsExactInstanceOfType<string>(issue.Body);
        Assert.IsNull(CauseIssueRenderer.FitIssue(body, []));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(238)]
    [DataRow(239)]
    public async Task MainIssueRendererIgnoresLegacyTitles(int titleLength)
    {
        var causePath = Path.Combine(_workspace.Path, "cause.json");
        var runContextPath = Path.Combine(_workspace.Path, "run-context.json");
        var lastSuccessfulPath = Path.Combine(_workspace.Path, "last-successful.json");
        var triggeringMergePath = Path.Combine(_workspace.Path, "triggering-merge.json");
        var candidateHistoryStatusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");
        await File.WriteAllTextAsync(
            causePath,
            JsonSerializer.Serialize(new
            {
                id = "main-failure",
                type = "main-repository-breakage",
                title = new string('x', titleLength),
                error_pattern = "Failure",
            }));
        await File.WriteAllTextAsync(runContextPath, """{"head_sha":"failed"}""");
        await File.WriteAllTextAsync(lastSuccessfulPath, """{"head_sha":"successful"}""");
        await File.WriteAllTextAsync(triggeringMergePath, "{}");
        await File.WriteAllTextAsync(candidateHistoryStatusPath, """{"state":"available"}""");

        var issue = CauseIssueRenderer.RenderCanonicalIssue(
            CiFailureJson.Read(causePath)!.AsObject(),
            CiFailureJson.ReadContract<RunContext>(runContextPath),
            ReadIssueEvidence(lastSuccessfulPath, triggeringMergePath, candidateHistoryStatusPath),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "main",
            pr: "0",
            jobs: "Build",
            row: "| occurrence |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(issue.Body), []));
        Assert.AreEqual(
            "[Main CI Failure] Main branch CI failure at failed",
            issue.Title);
    }

    [TestMethod]
    public async Task CauseJobNamesUseTrustedPerCauseAttribution()
    {
        var trustedJobsPath = Path.Combine(_workspace.Path, "failed-jobs.json");
        var buildCausePath = Path.Combine(_workspace.Path, "build-cause.json");
        var testCausePath = Path.Combine(_workspace.Path, "test-cause.json");
        var multiJobCausePath = Path.Combine(_workspace.Path, "multi-job-cause.json");
        await File.WriteAllTextAsync(
            trustedJobsPath,
            """[{"id":1,"name":"Build | [Linux](https://evil.example) @reviewers `quoted`"},{"id":2,"name":"Tests\r\nWindows"}]""");
        await File.WriteAllTextAsync(
            buildCausePath,
            """{"id":"build-failure","type":"infra-failure","title":"Build failure","error_pattern":"boom","job_ids":[1]}""");
        await File.WriteAllTextAsync(
            testCausePath,
            """{"id":"test-failure","type":"flaky-test","title":"Test failure","test_name":"Tests.Flaky","error_pattern":"boom","job_ids":[2]}""");
        await File.WriteAllTextAsync(multiJobCausePath, """{"job_ids":[2,1]}""");
        var failureDataDirectory = Directory.CreateDirectory(EvidenceDirectory).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(failureDataDirectory, "run-context.json"),
            """{"run_scope":"main"}""");

        var jobs = CiFailureJson.ReadContract<WorkflowJob[]>(trustedJobsPath)!;
        var buildCause = CiFailureJson.Read(buildCausePath)!.AsObject();
        var testCause = CiFailureJson.Read(testCausePath)!.AsObject();
        var multiJobCause = CiFailureJson.Read(multiJobCausePath)!.AsObject();
        var build = CauseIssueRenderer.JobNames(GetJobNames(buildCause, jobs), "display");
        var test = CauseIssueRenderer.JobNames(GetJobNames(testCause, jobs), "display");
        var multiJobNames = GetJobNames(multiJobCause, jobs);
        var plain = CauseIssueRenderer.JobNames(multiJobNames, "plain");
        var table = CauseIssueRenderer.JobNames(multiJobNames, "table");
        var occurrence = CreateTrustedOccurrence("main", "", plain);

        Assert.AreEqual(
            "`` Build | [Linux](https://evil.example) @reviewers `quoted` ``",
            build);
        Assert.AreEqual(
            "Tests Windows, Build | [Linux](https://evil.example) @reviewers `quoted`",
            plain);
        Assert.AreEqual("` Tests Windows `", test);
        Assert.AreEqual(
            "` Tests Windows `<br>`` Build \\| [Linux](https://evil.example) @reviewers `quoted` ``",
            table);
        Assert.AreEqual(
            "Tests Windows, Build | [Linux](https://evil.example) @reviewers `quoted`",
            occurrence["job"]!.GetValue<string>());

        var buildIssue = CauseIssueRenderer.RenderCanonicalIssue(
            buildCause,
            null,
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "pull-request",
            pr: "42",
            jobs: build,
            row: "| build occurrence |");
        var testIssue = CauseIssueRenderer.RenderCanonicalIssue(
            testCause,
            null,
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope: "pull-request",
            pr: "42",
            jobs: test,
            row: "| test occurrence |");

        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(buildIssue.Body), []));
        Assert.IsNotNull(CauseIssueRenderer.FitIssue(Assert.IsExactInstanceOfType<string>(testIssue.Body), []));
        Assert.Contains(
            "Build error leg: `` Build | [Linux](https://evil.example) @reviewers `quoted` ``\n",
            Assert.IsExactInstanceOfType<string>(buildIssue.Body),
            StringComparison.Ordinal);
        Assert.Contains(
            "Build error leg or test failing: ` Tests Windows ` / ` Tests.Flaky `\n",
            Assert.IsExactInstanceOfType<string>(testIssue.Body),
            StringComparison.Ordinal);
    }

    private static IEnumerable<string> GetJobNames(JsonObject cause, WorkflowJob[] jobs)
        => cause["job_ids"]!.AsArray().Select(id =>
            jobs.First(job => CiFailureJson.AsNormalizedNumber(job.Id) == CiFailureJson.ReadNormalizedNumber(id)).Name!);

    private static string RenderComment(string analysisPath, string jobsPath, string runUrl)
        => PrCommentRenderer.RenderFinalReport(
            CiFailureJson.ReadContract<AnalysisReport>(analysisPath)!,
            CiFailureJson.ReadContract<WorkflowJob[]>(jobsPath)!,
            runUrl,
            new PrCommentDetails());

    private static PublicationEvidence ReadIssueEvidence(
        string lastSuccessfulRunPath, string triggeringMergePath, string candidateHistoryStatusPath)
        => new(
            PullRequest: null,
            CiFailureJson.ReadContract<WorkflowRun>(lastSuccessfulRunPath),
            CiFailureJson.ReadContract<MergedPullRequest>(triggeringMergePath),
            CiFailureJson.ReadContract<CandidateHistoryStatus>(candidateHistoryStatusPath)?.State ?? CandidateHistoryState.Unavailable,
            Candidates: null);
}
