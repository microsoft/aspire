// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Infrastructure.Tests.TestServices;
using Xunit;

namespace AnalyzeCiFailure.Tests;

public class AnalyzeCiFailureAzureTests
{
    private const string ProjectId = "6db170e0-ca9e-4ab8-9ca3-0c971951b50a";
    private const string TimelineId = "45b18239-824d-4769-91ca-edc68d3ac2fc";
    private const string Token = "synthetic-bearer";
    private const string Api = "https://dev.azure.com/example/Build%20Lab/_apis/build/builds/42";
    private const string Results = "https://dev.azure.com/example/Build%20Lab/_build/results?buildId=42";
    private const string Job = "28a27d50-25a4-45d1-b888-ff6496622336";
    private const string TaskId = "2ac3a22c-c7e4-4b99-9ddf-c9c42448b2f4";
    private static readonly string s_syntheticPat = new string('a', 76) + "AZDO" + "0000";
    private static readonly AzureDevOpsCredential s_credential = new(Token, AzureDevOpsCredentialSource.AzureCli);

    [Theory]
    [InlineData(false, false, false, 0, 0, 0)]
    [InlineData(false, true, false, 1, 1, 0)]
    [InlineData(false, false, true, 1, 0, 1)]
    [InlineData(true, false, false, 0, 0, 0)]
    [InlineData(true, true, false, 1, 1, 0)]
    public async Task AzureCommandsWriteFindingsAndSignalIncompleteCoverage(
        bool useProviderCommand, bool hasDetailTimeline, bool hasUndiagnosedFailure, int expectedExitCode,
        int expectedUnexamined, int expectedMissing)
    {
        var details = hasDetailTimeline ? $$""","details":{"id":"{{TimelineId}}"}""" : "";
        var undiagnosed = hasUndiagnosedFailure
            ? $$"""{"id":"{{Job}}","name":"Missing log","type":"Task","state":"completed","result":"failed"},"""
            : "";
        var root = AnalysisCommands.CreateRootCommand(
            () => throw new InvalidOperationException("Azure analysis must not create a GitHub client."),
            () => CreateClient(request => request.RequestUri!.AbsoluteUri switch
            {
                Api + "?api-version=7.1" => Build(),
                Api + "/timeline?api-version=7.1" => Timeline($$"""
                    {{undiagnosed}}
                    {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
                     "issues":[{"type":"error","message":"Compilation failed"}]{{details}}}
                    """),
                _ => throw new InvalidOperationException("Unexpected request"),
            }),
            () => s_credential);
        using var output = new StringWriter();

        var result = root.Parse(useProviderCommand ? ["analyze-azure", "--build-url", Results] : ["analyze", Results]);
        Assert.Empty(result.Errors);
        var exitCode = await result.InvokeAsync(new InvocationConfiguration { Output = output, EnableDefaultExceptionHandler = false },
            TestContext.Current.CancellationToken);

        Assert.Equal(expectedExitCode, exitCode);
        using var actual = JsonDocument.Parse(output.ToString());
        using var expected = JsonDocument.Parse($$"""
            {
              "buildUrl": "{{Results}}",
              "result": "failed",
              "unexaminedDetailTimelines": {{expectedUnexamined}},
              "missingDiagnosticRecords": {{expectedMissing}},
              "omittedFindings": 0,
              "findings": [{
                "recordId": "{{TaskId}}",
                "parentId": null,
                "name": "Compile",
                "type": "Task",
                "result": "failed",
                "kind": "failed",
                "errors": ["Compilation failed"],
                "logExcerpt": null
              }]
            }
            """);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
            $"Expected:\n{expected.RootElement}\nActual:\n{actual.RootElement}");
    }

    [Theory]
    [InlineData(false, "succeeded")]
    [InlineData(true, "succeeded")]
    [InlineData(false, "skipped")]
    [InlineData(true, "skipped")]
    public async Task AzureCommandsIgnoreSuccessfulDetailParentsBesideIndependentFailure(bool useProviderCommand, string result)
    {
        var root = AnalysisCommands.CreateRootCommand(
            () => throw new InvalidOperationException("Azure analysis must not create a GitHub client."),
            () => CreateClient(request => request.RequestUri!.AbsoluteUri switch
            {
                Api + "?api-version=7.1" => Build(),
                Api + "/timeline?api-version=7.1" => Timeline($$"""
                    {"id":"{{Job}}","name":"Completed work","type":"Job","state":"completed","result":"{{result}}",
                     "log":{"id":5},"details":{"id":"{{TimelineId}}"} },
                    {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
                     "issues":[{"type":"error","message":"Compilation failed"}]}
                    """),
                _ => throw new InvalidOperationException("Successful detail parents must not trigger diagnostic requests."),
            }),
            () => s_credential);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await root.Parse(useProviderCommand ? ["analyze-azure", "--build-url", Results] : ["analyze", Results])
            .InvokeAsync(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false },
                TestContext.Current.CancellationToken);

        Assert.Equal("", error.ToString());
        Assert.Equal(0, exitCode);
        var report = JsonSerializer.Deserialize<AzureFailureReport>(output.ToString(), JsonSerializerOptions.Web)!;
        Assert.Equal(0, report.UnexaminedDetailTimelines);
        Assert.Equal(0, report.MissingDiagnosticRecords);
        Assert.Equal(0, report.OmittedFindings);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(Guid.Parse(TaskId), finding.RecordId);
        Assert.Equal("failed", finding.Kind);
        Assert.Equal("Compilation failed", Assert.Single(finding.Errors));
    }

    [Theory]
    [InlineData("")]
    [InlineData("&view=results")]
    public void ParsesBuildResultWithOptionalResultsView(string suffix)
    {
        Assert.Equal(Results, AzureBuildLink.Parse(Results + suffix).ResultsUrl);
        Assert.Equal(Results, AzureBuildLink.Parse(Results.Replace("?buildId=", "?view=results&buildId=", StringComparison.Ordinal)).ResultsUrl);
    }

    [Fact]
    public void ParsesEncodedUnicodeProjectAsOnePathSegment()
    {
        const string url = "https://dev.azure.com/example/Caf%C3%A9/_build/results?buildId=42";
        var link = AzureBuildLink.Parse(url);
        Assert.Equal("Caf\u00e9", link.Project);
        Assert.Equal(url, link.ResultsUrl);
    }

    [Theory]
    [InlineData("https://dev.azure.com/example/Build/_build/results?buildId=42&j=123&t=456")]
    [InlineData("https://dev.azure.com/example/Build/_build/results?buildId=42&attempt=2")]
    [InlineData("https://dev.azure.com/example/Build/_build/results?buildId=42&buildId=43")]
    [InlineData("https://dev.azure.com/example/Build/_build/results?buildId=42#logs")]
    [InlineData("https://dev.azure.com/example/Build/_build/results?buildId=2147483648")]
    [InlineData("https://dev.azure.com/example/a/../Build/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com/example/%2e%2e/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com/example/Build%2fOther/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com/example/Build%252fOther/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com/example/Build%5cOther/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com.evil.example/example/Build/_build/results?buildId=42")]
    [InlineData("https://dev.azure.com@elsewhere.example/example/Build/_build/results?buildId=42")]
    public void RejectsUnknownSelectorsAndNoncanonicalOrigins(string url)
    {
        Assert.Throws<ValidationException>(() => AzureBuildLink.Parse(url));
    }

    [Fact]
    public async Task ReportsJobTimeoutAndInterruptedChildWithoutDisguisingIndependentFailure()
    {
        const string otherTask = "3d78216f-0409-4c44-98dc-357190448164";
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"canceled","issues":[
                  {"type":"error","message":"The job running on agent demo ran longer than the maximum time of 60 minutes."}]},
                {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Publish artifact","type":"Task","state":"completed","result":"canceled"},
                {"id":"{{otherTask}}","name":"Verify docs","type":"Task","state":"completed","result":"failed","issues":[
                  {"type":"error","message":"Missing reference"}]}
                """),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(Results, report.BuildUrl);
        Assert.Equal("failed", report.Result);
        Assert.Collection(report.Findings,
            job =>
            {
                Assert.Equal("job_timeout_reported", job.Kind);
                Assert.Equal("canceled", job.Result);
            },
            child =>
            {
                Assert.Equal("interrupted_under_timed_out_job", child.Kind);
                Assert.Equal(Guid.Parse(Job), child.ParentId);
            },
            other =>
            {
                Assert.Equal("failed", other.Kind);
                Assert.Equal("Missing reference", Assert.Single(other.Errors));
            });
    }

    [Fact]
    public async Task ReadsOnlyTheSelectedBuildLogAndRedactsItsTail()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => FailedTaskTimeline(),
            "https://dev.azure.com/example/" + ProjectId + "/_apis/build/builds/42/logs/5?api-version=7.1" =>
                Respond(new string('a', 5000) + $"\nBuild error E42\npassword=hunter2\nBearer: {Token}\n{s_syntheticPat}", "text/plain"),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var finding = Assert.Single((await AnalyzeAsync(http)).Findings);

        Assert.Equal("failed", finding.Kind);
        var excerpt = Assert.IsType<string>(finding.LogExcerpt);
        Assert.EndsWith("\nBuild error E42\npassword=[REDACTED]\nBearer: [REDACTED]\n[REDACTED]", excerpt);
        Assert.Equal(4096, excerpt.Length);
    }

    [Fact]
    public async Task ReadsAnInterruptedJobLogWithoutClaimingATimeout()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(result: "canceled"),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"canceled","log":{"id":5} }
                """),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/5?api-version=7.1" =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Job interrupted", Encoding.UTF8, "text/plain") },
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var finding = Assert.Single((await AnalyzeAsync(http)).Findings);

        Assert.Equal("interruption_reported", finding.Kind);
        Assert.Equal("Job interrupted", finding.LogExcerpt);
    }

    [Fact]
    public async Task EmptyInterruptedJobLogDoesNotDiscardAnotherFailure()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"canceled","log":{"id":5} },
                {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
                 "issues":[{"type":"error","message":"Compilation failed"}]}
                """),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/5?api-version=7.1" =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("", Encoding.UTF8, "text/plain") },
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Equal("Compilation failed", Assert.Single(Assert.Single(report.Findings).Errors));
    }

    [Fact]
    public async Task DiagnosesContinuedErrorsWithoutTreatingThemAsHardFailures()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(result: "partiallySucceeded"),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"succeededWithIssues"},
                {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Lint","type":"Task","state":"completed","result":"succeededWithIssues",
                 "issues":[{"type":"error","message":"Lint failed"}]}
                """),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal("partiallySucceeded", report.Result);
        Assert.Collection(report.Findings,
            parent => Assert.Equal("parent_rollup", parent.Kind),
            task =>
            {
                Assert.Equal("succeeded_with_issues", task.Kind);
                Assert.Equal("Lint failed", Assert.Single(task.Errors));
            });
    }

    [Theory]
    [InlineData(false, "failed", "Task")]
    [InlineData(true, "failed", "Task")]
    [InlineData(false, "canceled", "Job")]
    [InlineData(true, "canceled", "Job")]
    public async Task AzureCommandsRetainOtherFindingsWhenScopedLogIsUnavailable(bool useProviderCommand, string result, string type)
    {
        var root = AnalysisCommands.CreateRootCommand(
            () => throw new InvalidOperationException("Azure analysis must not create a GitHub client."),
            () => CreateClient(request => request.RequestUri!.AbsoluteUri switch
            {
                Api + "?api-version=7.1" => Build(),
                Api + "/timeline?api-version=7.1" => Timeline($$"""
                    {"id":"{{Job}}","name":"Unavailable log","type":"{{type}}","state":"completed","result":"{{result}}","log":{"id":5} },
                    {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
                     "issues":[{"type":"error","message":"Compilation failed"}]}
                    """),
                $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/5?api-version=7.1" =>
                    Respond("", "text/plain", HttpStatusCode.NotFound),
                _ => throw new InvalidOperationException("Unexpected request"),
            }),
            () => s_credential);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await root.Parse(useProviderCommand ? ["analyze-azure", "--build-url", Results] : ["analyze", Results])
            .InvokeAsync(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false },
                TestContext.Current.CancellationToken);

        Assert.Equal("", error.ToString());
        Assert.Equal(1, exitCode);
        var report = JsonSerializer.Deserialize<AzureFailureReport>(output.ToString(), JsonSerializerOptions.Web)!;
        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Equal(0, report.UnexaminedDetailTimelines);
        Assert.Equal(0, report.OmittedFindings);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(Guid.Parse(TaskId), finding.RecordId);
        Assert.Equal("failed", finding.Kind);
        Assert.Equal("Compilation failed", Assert.Single(finding.Errors));
    }

    [Fact]
    public async Task ContinuedChildDoesNotExplainAnOtherwiseUndiagnosedFailedParent()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"failed"},
                {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Lint","type":"Task","state":"completed","result":"succeededWithIssues",
                 "issues":[{"type":"error","message":"Lint failed"}]}
                """),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Equal("succeeded_with_issues", Assert.Single(report.Findings).Kind);
    }

    [Fact]
    public async Task RetainsMainTimelineFindingWhileMarkingDetailEvidenceUnexamined()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
                 "details":{"id":"{{TaskId}}","url":"https://elsewhere.example/untrusted"},
                 "issues":[{"type":"error","message":"Compilation failed: {{s_syntheticPat}}"}]}
                """),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.UnexaminedDetailTimelines);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("failed", finding.Kind);
        Assert.Equal("Compilation failed: [REDACTED]", Assert.Single(finding.Errors));
    }

    [Theory]
    [InlineData(false, "failed", "failed")]
    [InlineData(true, "failed", "failed")]
    [InlineData(false, "succeededWithIssues", "succeeded_with_issues")]
    [InlineData(true, "succeededWithIssues", "succeeded_with_issues")]
    public async Task DetailOnlyChildDoesNotSuppressParentLog(bool childFirst, string result, string expectedKind)
    {
        var parent = $$"""
            {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"{{result}}","log":{"id":5} }
            """;
        var child = $$"""
            {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Compile","type":"Task","state":"completed","result":"{{result}}",
             "details":{"id":"{{TimelineId}}"} }
            """;
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(childFirst ? $"{child},{parent}" : $"{parent},{child}"),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/5?api-version=7.1" =>
                Respond("Compiler diagnostics", "text/plain"),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.UnexaminedDetailTimelines);
        Assert.Equal(0, report.MissingDiagnosticRecords);
        Assert.Equal(0, report.OmittedFindings);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(Guid.Parse(Job), finding.RecordId);
        Assert.Equal(result, finding.Result);
        Assert.Equal(expectedKind, finding.Kind);
        Assert.Equal("Compiler diagnostics", finding.LogExcerpt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableChildLogFallsBackToParentLog(bool childFirst)
    {
        var parent = $$"""
            {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"failed","log":{"id":5} }
            """;
        var child = $$"""
            {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Compile","type":"Task","state":"completed","result":"failed","log":{"id":6} }
            """;
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(childFirst ? $"{child},{parent}" : $"{parent},{child}"),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/5?api-version=7.1" =>
                Respond("Parent diagnostics", "text/plain"),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/6?api-version=7.1" =>
                Respond("", "text/plain", HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Equal(0, report.UnexaminedDetailTimelines);
        Assert.Equal(0, report.OmittedFindings);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(Guid.Parse(Job), finding.RecordId);
        Assert.Equal("failed", finding.Kind);
        Assert.Equal("Parent diagnostics", finding.LogExcerpt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvidencedChildStillMakesParentARollupWithoutReadingItsLog(bool childFirst)
    {
        var parent = $$"""
            {"id":"{{Job}}","name":"Build","type":"Job","state":"completed","result":"failed","log":{"id":5} }
            """;
        var child = $$"""
            {"id":"{{TaskId}}","parentId":"{{Job}}","name":"Compile","type":"Task","state":"completed","result":"failed","log":{"id":6} }
            """;
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(childFirst ? $"{child},{parent}" : $"{parent},{child}"),
            $"https://dev.azure.com/example/{ProjectId}/_apis/build/builds/42/logs/6?api-version=7.1" =>
                Respond("Child diagnostics", "text/plain"),
            _ => throw new InvalidOperationException("A parent with an evidenced child must not read its own log."),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(0, report.MissingDiagnosticRecords);
        Assert.Collection(report.Findings,
            finding => Assert.Equal((Guid.Parse(childFirst ? TaskId : Job), childFirst ? "failed" : "parent_rollup"),
                (finding.RecordId, finding.Kind)),
            finding => Assert.Equal((Guid.Parse(childFirst ? Job : TaskId), childFirst ? "parent_rollup" : "failed"),
                (finding.RecordId, finding.Kind)));
        Assert.Equal("Child diagnostics", Assert.Single(report.Findings, finding => finding.LogExcerpt is not null).LogExcerpt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    public async Task DetailOnlyFailureDoesNotDiscardOtherVerifiedFindings(int verifiedCount)
    {
        var detailOnly = $$"""
            {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
             "details":{"id":"{{TaskId}}","url":"https://elsewhere.example/untrusted"} }
            """;
        var verified = Enumerable.Range(1, verifiedCount).Select(number =>
        {
            var id = new Guid(number, 0, 0, new byte[8]);
            return $$"""
                {"id":"{{id:D}}","name":"Verify","type":"Job","state":"completed","result":"failed",
                 "issues":[{"type":"error","message":"Verification failed"}]}
                """;
        });
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(string.Join(',', verified.Append(detailOnly))),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.UnexaminedDetailTimelines);
        Assert.Equal(verifiedCount, report.Findings.Count);
        Assert.All(report.Findings, finding => Assert.Equal("Verification failed", Assert.Single(finding.Errors)));
    }

    [Theory]
    [InlineData("43", "Build Lab", "example", "42")]
    [InlineData("42", "Other Project", "example", "42")]
    [InlineData("42", "Build Lab", "elsewhere", "42")]
    [InlineData("42", "Build Lab", "example", "43")]
    public async Task RejectsMismatchedBuildOrTimelineBeforeReadingLogs(string id, string project, string organization, string timelineBuild)
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(id, project, organization),
            Api + "/timeline?api-version=7.1" when id == "42" && project == "Build Lab" && organization == "example" =>
                Timeline("""{"type":"Task"}""", timelineBuild),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var exception = await Assert.ThrowsAsync<ValidationException>(() => AnalyzeAsync(http));

        Assert.Contains(timelineBuild == "42" ? "does not match" : "mismatched", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("metadata", HttpStatusCode.NotFound)]
    [InlineData("timeline", HttpStatusCode.NotFound)]
    [InlineData("log", HttpStatusCode.Unauthorized)]
    [InlineData("log", HttpStatusCode.Forbidden)]
    [InlineData("log", HttpStatusCode.InternalServerError)]
    public async Task MissingLogFallbackDoesNotHideMetadataOrOtherHttpFailures(string operation, HttpStatusCode status)
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" when operation != "metadata" => Build(),
            Api + "/timeline?api-version=7.1" when operation == "log" => FailedTaskTimeline(),
            _ => Respond(Token, "text/plain", status),
        });

        var exception = await Assert.ThrowsAsync<ValidationException>(() => AnalyzeAsync(http));

        var description = operation switch
        {
            "metadata" => "build metadata",
            "timeline" => "build timeline",
            _ => "build log 5",
        };
        var variable = AzureBuildEvidenceClient.TokenVariable;
        Assert.Equal(status switch
        {
            HttpStatusCode.Unauthorized => $"Azure DevOps evidence unavailable: Azure DevOps rejected the access token for {description} (HTTP 401); it is expired, malformed or not issued for Azure DevOps. Run 'az login' again, or set {variable} to a current Azure DevOps Microsoft Entra access token.",
            HttpStatusCode.Forbidden => $"Azure DevOps evidence unavailable: the Azure CLI signed-in identity cannot read {description} of build 42 in example/Build Lab (HTTP 403). Sign in with 'az login' as an identity with read access to the project's builds, or set {variable}.",
            HttpStatusCode.NotFound => $"Azure DevOps evidence unavailable: build 42 in example/Build Lab was not found (HTTP 404) reading {description}. Check the build URL; a project the identity cannot access also reads as not found.",
            _ => $"Azure DevOps {description} request failed (HTTP {(int)status}).",
        }, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)]
    public async Task StopsAtFailedHttpResponseWithoutExposingHeadersOrBody(HttpStatusCode status)
    {
        using var http = CreateClient(request =>
        {
            Assert.Equal(Api + "?api-version=7.1", request.RequestUri!.AbsoluteUri);
            var response = Respond(Token, "text/plain", status);
            response.Headers.Location = new Uri($"https://elsewhere.example/{Token}");
            return response;
        });

        var exception = await Assert.ThrowsAsync<ValidationException>(() => AnalyzeAsync(http));

        Assert.StartsWith(status == HttpStatusCode.Forbidden
            ? "Azure DevOps evidence unavailable: the Azure CLI signed-in identity cannot read build metadata of build 42"
            : $"Azure DevOps evidence unavailable: Azure DevOps rejected the access token for build metadata (HTTP {(int)status});", exception.Message);
        Assert.DoesNotContain(Token, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false,
        "Azure DevOps evidence unavailable: Azure DevOps rejected the access token for build metadata (HTTP 401); it is expired, malformed or not issued for Azure DevOps. Run 'az login' again, or set ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN to a current Azure DevOps Microsoft Entra access token.")]
    [InlineData(HttpStatusCode.Unauthorized, true,
        "Azure DevOps evidence unavailable: Azure DevOps rejected the access token for build metadata (HTTP 401); it is expired, malformed or not issued for Azure DevOps. Set ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN to a current Azure DevOps Microsoft Entra access token, or unset it to use the Azure CLI sign-in ('az login').")]
    [InlineData(HttpStatusCode.Forbidden, false,
        "Azure DevOps evidence unavailable: the Azure CLI signed-in identity cannot read build metadata of build 42 in example/Build Lab (HTTP 403). Sign in with 'az login' as an identity with read access to the project's builds, or set ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN.")]
    [InlineData(HttpStatusCode.Forbidden, true,
        "Azure DevOps evidence unavailable: the identity of the ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN token cannot read build metadata of build 42 in example/Build Lab (HTTP 403). Set it to a token for an identity with read access to the project's builds.")]
    public async Task RejectedCredentialRemedyMatchesWhereTheTokenCameFrom(HttpStatusCode status, bool fromVariable, string expected)
    {
        using var http = CreateClient(_ => Respond(Token, "text/plain", status));

        var exception = await Assert.ThrowsAsync<ValidationException>(() =>
            AnalyzeAsync(http, fromVariable ? AzureDevOpsCredentialSource.Variable : AzureDevOpsCredentialSource.AzureCli));

        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData(false, "az", new[] { "account", "get-access-token" })]
    [InlineData(true, "cmd.exe", new[] { "/d", "/c", "az", "account", "get-access-token" })]
    public void AzureCliRunsThroughCmdOnlyOnWindows(bool windows, string fileName, string[] arguments)
    {
        var command = AzureBuildEvidenceClient.AzureCliCommand(["account", "get-access-token"], windows);

        Assert.Equal(fileName, command.FileName);
        Assert.Equal(arguments, command.Arguments);
    }

    [Fact]
    public async Task AzureLogBudgetDoesNotDiscardVerifiedTimelineFailure()
    {
        var jobs = Enumerable.Range(1, 9).Select(number =>
        {
            var id = new Guid(number, 0, 0, new byte[8]);
            return $$"""{"id":"{{id:D}}","name":"Job","type":"Job","state":"completed","result":"canceled","log":{"id":{{number}}} }""";
        });
        var failure = $$"""
            {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
             "issues":[{"type":"error","message":"Compilation failed"}]}
            """;
        var requestedLogs = 0;
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(string.Join(',', jobs.Append(failure))),
            _ when ++requestedLogs <= 8 => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Job interrupted", Encoding.UTF8, "text/plain")
            },
            _ => throw new InvalidOperationException("Exceeded the log budget")
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(8, requestedLogs);
        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Equal("Compilation failed", Assert.Single(Assert.Single(report.Findings, finding => finding.RecordId == Guid.Parse(TaskId)).Errors));
    }

    [Fact]
    public async Task AzureFindingBudgetRetainsVerifiedSubset()
    {
        var jobs = Enumerable.Range(1, 201).Select(number =>
        {
            var id = new Guid(number, 0, 0, new byte[8]);
            return $$"""
                {"id":"{{id:D}}","name":"Job","type":"Job","state":"completed","result":"failed",
                 "issues":[{"type":"error","message":"Build failed"}]}
                """;
        });
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline(string.Join(',', jobs)),
            _ => throw new InvalidOperationException("Unexpected request")
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(200, report.Findings.Count);
        Assert.Equal(1, report.OmittedFindings);
    }

    [Fact]
    public async Task StopsReadingOverLimitEvenWithoutContentLength()
    {
        const int limit = 1024 * 1024;
        using var body = new GitHubDownloadStream(new string('a', limit + 16 * 1024));
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => FailedTaskTimeline(),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("text/plain") } },
            },
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Empty(report.Findings);
        Assert.Equal(limit + 1, body.BytesRead);
    }

    [Fact]
    public async Task ReportsMissingEvidenceWithoutInventingFindings()
    {
        using var http = CreateClient(request => request.RequestUri!.AbsoluteUri switch
        {
            Api + "?api-version=7.1" => Build(),
            Api + "/timeline?api-version=7.1" => Timeline($$"""
                {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed"}
                """),
            _ => throw new InvalidOperationException("Unexpected request"),
        });

        var report = await AnalyzeAsync(http);

        Assert.Equal(1, report.MissingDiagnosticRecords);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task NeverMakesARequestWithoutExplicitAzureCredential()
    {
        using var http = CreateClient(_ => throw new InvalidOperationException("Unexpected request"));

        var exception = await Assert.ThrowsAsync<ValidationException>(() =>
            AzureBuildAnalysis.AnalyzeAsync(http, AzureBuildLink.Parse(Results), null, TestContext.Current.CancellationToken));

        Assert.Contains(AzureBuildEvidenceClient.TokenVariable, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "cli-token", false, 1)]
    [InlineData("explicit-token", "explicit-token", true, 0)]
    [InlineData(" explicit-token\n", "explicit-token", true, 0)]
    public void TokenVariableWinsWhenSetAndOnlyAnUnsetOneFallsBackToTheAzureCli(
        string? variable, string expected, bool fromVariable, int cliCalls)
    {
        var calls = 0;

        var credential = AzureBuildEvidenceClient.ResolveToken(variable, () =>
        {
            calls++;
            return "cli-token";
        });

        Assert.Equal((new AzureDevOpsCredential(expected, fromVariable ? AzureDevOpsCredentialSource.Variable : AzureDevOpsCredentialSource.AzureCli), cliCalls), (credential, calls));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyTokenVariableIsReportedInsteadOfFallingBackToAnotherIdentity(string variable)
    {
        var exception = Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ResolveToken(
            variable, () => throw new InvalidOperationException("An explicitly set variable must not fall back to the Azure CLI.")));

        Assert.Equal(
            $"Azure DevOps evidence unavailable: {AzureBuildEvidenceClient.TokenVariable} is set but empty. Set it to an Azure DevOps Microsoft Entra access token, or unset it to use the Azure CLI sign-in ('az login').",
            exception.Message);
    }

    [Fact]
    public void AzureCliTokenIsReadWithTheAzureDevOpsResourceAndTrimmed()
    {
        IReadOnlyList<string>? arguments = null;

        var token = AzureBuildEvidenceClient.ReadAzureCliToken((args, _) =>
        {
            arguments = args;
            return Task.FromResult(new Aspire.TestTools.ProcessResult(0, "cli-token\n", ""));
        }, TimeSpan.FromSeconds(5));

        Assert.Equal("cli-token", token);
        Assert.Equal(["account", "get-access-token", "--resource", AzureBuildEvidenceClient.AzureDevOpsResource, "--query", "accessToken", "-o", "tsv"], arguments);
    }

    [Fact]
    public void MissingAzureCliIsReportedWithHowToProvideAToken()
    {
        var exception = Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ReadAzureCliToken(
            (_, _) => throw new System.ComponentModel.Win32Exception("No such file or directory"), TimeSpan.FromSeconds(5)));

        Assert.Equal(MissingAzureCliMessage, exception.Message);
    }

    [Fact]
    public void WindowsCommandNotFoundExitIsReportedAsAMissingAzureCli()
    {
        // cmd.exe /c az exits with 9009 when no az.cmd is on PATH.
        var exception = Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ReadAzureCliToken(
            (_, _) => Task.FromResult(new Aspire.TestTools.ProcessResult(9009, "", "'az' is not recognized as an internal or external command,")),
            TimeSpan.FromSeconds(5)));

        Assert.Equal(MissingAzureCliMessage, exception.Message);
    }

    [Fact]
    public void AzureCliSignInFailureReportsTheCliReasonButNeverItsOutput()
    {
        var exception = Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ReadAzureCliToken(
            (_, _) => Task.FromResult(new Aspire.TestTools.ProcessResult(1, "partial-secret-output",
                "ERROR: Please run 'az login' to setup account.\nTraceback follows")),
            TimeSpan.FromSeconds(5)));

        Assert.Equal(
            "Azure DevOps evidence unavailable: the Azure CLI could not issue an Azure DevOps token (exit code 1): ERROR: Please run 'az login' to setup account. " +
            $"Sign in with 'az login', or set {AzureBuildEvidenceClient.TokenVariable} to an Azure DevOps Microsoft Entra access token.",
            exception.Message);
        Assert.DoesNotContain("partial-secret-output", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HungAzureCliIsStoppedAtItsTimeoutAndReported()
    {
        var cancelled = false;

        var exception = await Task.Run(() => Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ReadAzureCliToken(
            async (_, ct) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }
                return new Aspire.TestTools.ProcessResult(0, "late-token", "");
            },
            TimeSpan.FromMilliseconds(50)))).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(cancelled, "The Azure CLI run must be cancelled so the runner stops the process.");
        Assert.Equal(
            "Azure DevOps evidence unavailable: the Azure CLI did not return a token within 0.05 seconds and was stopped. " +
            $"Sign in with 'az login', or set {AzureBuildEvidenceClient.TokenVariable} to an Azure DevOps Microsoft Entra access token.",
            exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("two words")]
    public void AzureCliOutputThatIsNotATokenIsNotUsed(string output)
    {
        var exception = Assert.Throws<ValidationException>(() => AzureBuildEvidenceClient.ReadAzureCliToken(
            (_, _) => Task.FromResult(new Aspire.TestTools.ProcessResult(0, output, "")), TimeSpan.FromSeconds(5)));

        Assert.Equal(
            "Azure DevOps evidence unavailable: the Azure CLI returned no usable access token. " +
            $"Sign in with 'az login', or set {AzureBuildEvidenceClient.TokenVariable} to an Azure DevOps Microsoft Entra access token.",
            exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AzureCommandsReportAnUnavailableCredentialWithoutAnyRequest(bool useProviderCommand)
    {
        var root = AnalysisCommands.CreateRootCommand(
            () => throw new InvalidOperationException("Azure analysis must not create a GitHub client."),
            () => CreateClient(_ => throw new InvalidOperationException("No request may be sent without a credential.")),
            () => AzureBuildEvidenceClient.ResolveToken(null, () => AzureBuildEvidenceClient.ReadAzureCliToken(
                (_, _) => throw new System.ComponentModel.Win32Exception("No such file or directory"), TimeSpan.FromSeconds(5))));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await root.Parse(useProviderCommand ? ["analyze-azure", "--build-url", Results] : ["analyze", Results])
            .InvokeAsync(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false },
                TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Equal("", output.ToString());
        Assert.Contains(MissingAzureCliMessage, error.ToString(), StringComparison.Ordinal);
    }

    private static string MissingAzureCliMessage =>
        "Azure DevOps evidence unavailable: the Azure CLI ('az') was not found on PATH. Install it and run 'az login', " +
        $"or set {AzureBuildEvidenceClient.TokenVariable} to an Azure DevOps Microsoft Entra access token.";

    private static Task<AzureFailureReport> AnalyzeAsync(HttpClient http, AzureDevOpsCredentialSource source = AzureDevOpsCredentialSource.AzureCli)
        => AzureBuildAnalysis.AnalyzeAsync(http, AzureBuildLink.Parse(Results), new(Token, source), TestContext.Current.CancellationToken);

    private static HttpClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> response)
        => new(new GitHubHttpMessageHandler((request, _) =>
        {
            Assert.Equal("dev.azure.com", request.RequestUri!.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(Token, request.Headers.Authorization.Parameter);
            return Task.FromResult(response(request));
        }));

    private static HttpResponseMessage Build(string id = "42", string project = "Build Lab", string organization = "example", string result = "failed")
        => Respond($$"""
            {"id":{{id}},"status":"completed","result":"{{result}}","project":{"id":"{{ProjectId}}","name":"{{project}}"},
             "url":"https://dev.azure.com/{{organization}}/{{ProjectId}}/_apis/build/builds/42"}
            """, "application/json");

    private static HttpResponseMessage Timeline(string records, string id = "42")
        => Respond($$"""
            {"id":"{{TimelineId}}","url":"https://dev.azure.com/example/{{ProjectId}}/_apis/build/builds/{{id}}/timeline/{{TimelineId}}",
             "records":[{{records}}]}
            """, "application/json");

    private static HttpResponseMessage FailedTaskTimeline()
        => Timeline($$"""
            {"id":"{{TaskId}}","name":"Compile","type":"Task","state":"completed","result":"failed",
             "log":{"id":5,"url":"https://elsewhere.example/logs/987"} }
            """);

    private static HttpResponseMessage Respond(string text, string mediaType, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(text, Encoding.UTF8, mediaType) };
}
