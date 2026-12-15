// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using AnalyzeCiFailure;
using Aspire.TestTools;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Provides isolated workspaces and shared fixtures for analyzer scenarios.</summary>
public abstract partial class AnalyzeCiFailureScenario(ITestOutputHelper output) : IDisposable
{
    protected readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create(output);
    private readonly List<HttpClient> _httpClients = [];

    protected readonly HashSet<string> _invocationDirectories = new(StringComparer.Ordinal);
    private string? _collectedEvidenceDirectory;
    private string? _replayDirectory;
    protected string? _invocationDirectory;
    protected string EvidenceDirectory => _collectedEvidenceDirectory ?? Path.Combine(_workspace.Path, "ci-failure-analysis", "evidence");
    protected string ReplayDirectory => _replayDirectory ?? Path.Combine(_workspace.Path, "ci-failure-analysis", "replay");
    protected string RecoveryDirectory(string stage) => Path.Combine(_invocationDirectory ?? Path.Combine(_workspace.Path, "ci-failure-analysis"), "recovery", stage);

    public void Dispose()
    {
        foreach (var client in _httpClients)
        {
            client.Dispose();
        }
        foreach (var directory in _invocationDirectories)
        {
            TemporaryWorkspace.DeleteDirectoryWithRetries(new DirectoryInfo(directory));
        }
        _workspace.Dispose();
    }

    protected static string[] GetWorkflowCommandLines(string output)
        => output.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("::", StringComparison.Ordinal))
            .ToArray();

    protected static string CreateCause(string id, string type, int jobId, params int[] additionalJobIds)
    {
        var testName = type == "flaky-test" ? ",\"test_name\":\"Tests.Flaky\"" : string.Empty;

        return $$"""{"id":"{{id}}","type":"{{type}}","title":"Failure"{{testName}},"error_pattern":"boom","job_ids":{{JsonSerializer.Serialize(new[] { jobId }.Concat(additionalJobIds))}}}""";
    }

    protected async Task<CommandResult> RunValidationScriptAsync(string _)
    {
        try
        {
            AnalyzeCiFailureFixtures.Write(_workspace.Path);
        }
        catch (Exception ex) when (ex is AnalyzeCiFailure.ValidationException or JsonException or IOException or InvalidOperationException)
        {
            return new(ExitCode: 1, "::error::" + AnalyzeCiFailure.CiFailureJson.Display(ex.Message) + "\n");
        }
        return await RunCommandAsync(
            ["validate", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path,
                "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output")]);
    }

    protected async Task<CommandResult> RunCommandAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        Func<GitHubApiClient>? createGitHubClient = null)
    {
        var overrides = new Dictionary<string, string>(environment ?? new Dictionary<string, string>());
        overrides.TryAdd("GITHUB_STEP_SUMMARY", Path.Combine(_workspace.Path, "step-summary"));
        // Keep parser diagnostics in English without changing the culture of other tests.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var exitCode = await Program.RunAsync(
            WithFixtureEvidence(arguments).ToArray(),
            createGitHubClient ?? (() => CreateGitHubClient(overrides)),
            new AnalysisCommandContext(_workspace.Path, TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr), overrides),
            timeout.Token);

        return RecordCommandResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    protected Task<CommandResult> RunCommandProcessAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null)
        => RunProcessAsync(
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            ["exec", "--runtimeconfig", Path.ChangeExtension(typeof(AnalyzeCiFailureScenario).Assembly.Location, ".runtimeconfig.json"),
                typeof(AnalyzeCiFailure.TestHost.CommandHost).Assembly.Location, .. arguments],
            new Dictionary<string, string>(environment ?? new Dictionary<string, string>())
            {
                // Library diagnostics must match the English assertions regardless of the host UI culture.
                ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1"
            });

    protected async Task<CommandResult> RunStrictValidationAsync(string evidence, string proposal)
    {
        var data = Directory.CreateDirectory(EvidenceDirectory).FullName;
        var analysis = Directory.CreateDirectory(Path.Combine(_workspace.Path, "ci-analysis-output")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "evidence.json"), evidence);
        await File.WriteAllTextAsync(Path.Combine(analysis, "proposal.json"), proposal);
        return await RunCommandAsync(["validate", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path, "--analysis-dir", analysis]);
    }

    protected async Task<CommandResult> RunHistoryScriptAsync(
        string fakeGh,
        string failedRunCreatedAt,
        string outputPath,
        long failedRunId = 25)
    {
        var fakeBinDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "fake-bin")).FullName;
        var fakeGhPath = Path.Combine(fakeBinDirectory, "gh");
        await WriteExecutableAsync(fakeGhPath, fakeGh);

        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{fakeBinDirectory}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            ["GH_CALL_LOG"] = Path.Combine(_workspace.Path, "gh-calls.log"),
            ["GH_CALL_COUNT_FILE"] = Path.Combine(_workspace.Path, "gh-call-count"),
        };
        return await RunFunctionAsync(async () =>
        {
            using var api = CreateGitHubClient(environment);
            var github = new AnalyzeCiFailure.AnalysisGitHubClient(api, CancellationToken.None);
            var run = await new AnalyzeCiFailure.BranchHistoryReader(github, "microsoft/aspire").FindLastSuccessfulRunAsync("137649006", failedRunCreatedAt, failedRunId);
            AnalyzeCiFailure.CiFailureJson.Write(outputPath, run);
            return "";
        });
    }

    protected async Task<CommandResult> RunCandidateScriptAsync(string fakeGh, string candidatesPath, string statusPath)
    {
        var fakeBinDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "fake-bin")).FullName;
        var fakeGhPath = Path.Combine(fakeBinDirectory, "gh");
        await WriteExecutableAsync(fakeGhPath, fakeGh);

        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{fakeBinDirectory}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            ["GH_CALL_LOG"] = Path.Combine(_workspace.Path, "gh-calls.log"),
        };
        return await RunFunctionAsync(async () =>
        {
            using var api = CreateGitHubClient(environment);
            var github = new AnalyzeCiFailure.AnalysisGitHubClient(api, CancellationToken.None);
            var (candidates, state) = await new AnalyzeCiFailure.BranchHistoryReader(github, "microsoft/aspire").FindCandidateMergesAsync("trusted-success", "trusted-failure");
            AnalyzeCiFailure.CiFailureJson.WriteContract(candidatesPath, candidates);
            AnalyzeCiFailure.CiFailureJson.WriteContract(statusPath, new AnalyzeCiFailure.CandidateHistoryStatus { State = state });
            return "";
        });
    }

    protected async Task<string> CreateFakeGhAsync(string script)
    {
        var fakeBinDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, $"fake-bin-{Guid.NewGuid():N}")).FullName;
        var fakeGhPath = Path.Combine(fakeBinDirectory, "gh");
        await WriteExecutableAsync(fakeGhPath, script);

        return fakeGhPath;
    }

    protected static Task WriteExecutableAsync(string path, string script)
        => ExecutableFile.WriteAsync(path, script);

    protected static async Task WriteZipEntryAsync(ZipArchive archive, string name, string contents)
    {
        var entry = archive.CreateEntry(name);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(contents);
    }

    protected async Task WritePersistenceFixtureAsync(
        string analysis,
        string runContext,
        string run,
        string trustedFailedJobs,
        string triggeringMerge,
        string lastSuccessfulRun,
        string candidateMerges,
        string prMetadata = "{}",
        string candidateHistoryStatus = """{"state":"available"}""")
    {
        var analysisDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "ci-analysis-output")).FullName;
        var failureDataDirectory = Directory.CreateDirectory(EvidenceDirectory).FullName;
        Directory.CreateDirectory(Path.Combine(failureDataDirectory, "diagnostics"));
        Directory.CreateDirectory(Path.Combine(failureDataDirectory, "history"));
        await File.WriteAllTextAsync(Path.Combine(analysisDirectory, "analysis-result.json"), analysis);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "run-context.json"), runContext);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/run.json"), run);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/failed-jobs.json"), trustedFailedJobs);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/triggering-merge-pr.json"), triggeringMerge);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/last-successful-main-run.json"), lastSuccessfulRun);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/candidate-merges.json"), candidateMerges);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/candidate-merge-history-status.json"), candidateHistoryStatus);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/pr-metadata.json"), prMetadata);
    }

    protected Task<CommandResult> RunSummaryAsync(string outputPath)
        => RunFunctionAsync(() =>
        {
            var analysis = AnalyzeCiFailure.CiFailureJson.ReadContract<AnalyzeCiFailure.AnalysisReport>(
                Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json"))!;
            var paths = new AnalyzeCiFailure.EvidencePaths(EvidenceDirectory);
            var context = AnalyzeCiFailure.CiFailureJson.ReadContract<AnalyzeCiFailure.RunContext>(Path.Combine(paths.RootDirectory, "run-context.json"))!;
            var jobs = AnalyzeCiFailure.CiFailureJson.Read(paths.FailedJobs);
            var evidence = new AnalyzeCiFailure.RunEvidence(
                context,
                AnalyzeCiFailure.CiFailureJson.ReadContract<AnalyzeCiFailure.WorkflowRun>(paths.Run)!,
                AnalyzeCiFailure.CiFailureJson.ToContract<System.Collections.Immutable.ImmutableArray<AnalyzeCiFailure.WorkflowJob>>(jobs));
            AnalyzeCiFailure.CiFailureJson.WriteContract(
                outputPath,
                AnalyzeCiFailure.RunSummaryBuilder.Create(
                    analysis,
                    evidence,
                    AnalyzeCiFailureFixtures.ReadPublication(paths, context),
                    "2026-08-31T12:00:00Z"));
            return "";
        });

    protected string _lastStandardOutput = "";
    protected string _lastStandardError = "";

    protected async Task<System.Text.Json.Nodes.JsonArray> ReadHttpRequestsAsync()
        => new((await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "http-requests.jsonl")))
            .Select(text => System.Text.Json.Nodes.JsonNode.Parse(text)).ToArray());

    protected GitHubApiClient CreateGitHubClient(IReadOnlyDictionary<string, string>? environment = null)
        => CreateGitHubClient(new AnalyzeCiFailure.TestServices.GitHubFixtureHandler(_workspace.Path, environment), disposeHandler: true);

    private protected GitHubApiClient CreateGitHubClient(HttpMessageHandler handler, bool disposeHandler = false)
    {
        var http = new HttpClient(handler, disposeHandler);
        _httpClients.Add(http);
        return new GitHubApiClient(
            http,
            _ => Task.FromResult("fixture-token"),
            new Uri("https://api.github.com/"));
    }

    protected async Task<CommandResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null,
        string? workingDirectory = null)
    {
        using var process = new Process();
        process.StartInfo.FileName = fileName;
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
        process.StartInfo.WorkingDirectory = workingDirectory ?? _workspace.Path;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardInput = standardInput is not null;
        process.StartInfo.UseShellExecute = false;
        // Fixture reports must not append to the hosting Actions job's real summary.
        process.StartInfo.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(_workspace.Path, "step-summary");
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                process.StartInfo.Environment[name] = value;
            }
        }

        process.Start();
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);

        return RecordCommandResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private CommandResult RecordCommandResult(int exitCode, string stdout, string stderr)
    {
        _lastStandardOutput = stdout;
        _lastStandardError = stderr;
        var text = stdout + stderr;
        var namedPaths = text.Split('\n')
            .Where(line => line.StartsWith("workspace_dir=", StringComparison.Ordinal) ||
                line.StartsWith("evidence_dir=", StringComparison.Ordinal) || line.StartsWith("replay_dir=", StringComparison.Ordinal))
            .Select(line => line.TrimEnd('\r').Split('=', count: 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        if (namedPaths.TryGetValue("workspace_dir", out var invocation))
        {
            _invocationDirectories.Add(invocation);
            _invocationDirectory = invocation;
            _replayDirectory = namedPaths["replay_dir"];
            if (Directory.Exists(namedPaths["evidence_dir"]))
            {
                _collectedEvidenceDirectory = namedPaths["evidence_dir"];
            }
        }
        return new CommandResult(exitCode, text);
    }

    private IReadOnlyList<string> WithFixtureEvidence(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0 || arguments.Contains("--evidence-dir") || arguments.Contains("--help") ||
            arguments[^1].StartsWith("--", StringComparison.Ordinal) ||
            arguments[0] is not ("validate" or "publish" or "replay"))
        {
            return arguments;
        }
        var workingIndex = arguments.ToList().IndexOf("--working-dir");
        var directory = workingIndex >= 0 && workingIndex + 1 < arguments.Count ? arguments[workingIndex + 1] : _workspace.Path;
        return [.. arguments, "--evidence-dir", directory == _workspace.Path ? EvidenceDirectory : Path.Combine(directory, "ci-failure-analysis", "evidence")];
    }

    protected async Task WriteValidationFixtureAsync(
        string analysis,
        string runContext,
        string trustedFailedJobs,
        string? causeFileName = null,
        string? cause = null,
        bool writeTrustedTestFailures = true,
        string testEvidenceState = "complete")
    {
        var analysisDirectory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var failureDataDirectory = EvidenceDirectory;
        Directory.CreateDirectory(analysisDirectory);
        Directory.CreateDirectory(failureDataDirectory);
        Directory.CreateDirectory(Path.Combine(failureDataDirectory, "diagnostics"));
        Directory.CreateDirectory(Path.Combine(failureDataDirectory, "history"));

        await File.WriteAllTextAsync(Path.Combine(analysisDirectory, "analysis-result.json"), analysis);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "run-context.json"), runContext);
        await File.WriteAllTextAsync(Path.Combine(failureDataDirectory, "diagnostics/failed-jobs.json"), trustedFailedJobs);
        await File.WriteAllTextAsync(
            Path.Combine(failureDataDirectory, "diagnostics/run.json"),
            """{"id":123,"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""");
        await File.WriteAllTextAsync(
            Path.Combine(failureDataDirectory, "test-evidence.json"),
            JsonSerializer.Serialize(new { state = testEvidenceState }));
        if (writeTrustedTestFailures)
        {
            var trustedTestFailures = new List<Dictionary<string, string>>();
            using var analysisDocument = JsonDocument.Parse(analysis);
            if (analysisDocument.RootElement.TryGetProperty("failed_tests", out var failedTests) &&
                failedTests.ValueKind == JsonValueKind.Array)
            {
                foreach (var failedTest in failedTests.EnumerateArray())
                {
                    if (failedTest.ValueKind == JsonValueKind.Object &&
                        failedTest.TryGetProperty("name", out var name) &&
                        name.ValueKind == JsonValueKind.String &&
                        failedTest.TryGetProperty("job", out var job) &&
                        job.ValueKind == JsonValueKind.String &&
                        failedTest.TryGetProperty("error", out var error) &&
                        error.ValueKind == JsonValueKind.String)
                    {
                        trustedTestFailures.Add(new Dictionary<string, string>
                        {
                            ["test"] = name.GetString()!,
                            ["job"] = job.GetString()!,
                            ["error"] = error.GetString()!,
                            ["stack_trace"] =
                                failedTest.TryGetProperty("stack_trace", out var stackTrace) &&
                                stackTrace.ValueKind == JsonValueKind.String
                                    ? stackTrace.GetString()!
                                    : string.Empty,
                        });
                    }
                }
            }
            await File.WriteAllTextAsync(
                Path.Combine(failureDataDirectory, "test-failures.json"),
                JsonSerializer.Serialize(trustedTestFailures));
        }
        if (causeFileName is not null && cause is not null)
        {
            await WriteCauseFilesAsync(new Dictionary<string, string> { [causeFileName] = cause });
        }
    }

    protected async Task WriteValidationFixtureAsync(
        string analysis,
        string runContext,
        string trustedFailedJobs,
        IReadOnlyDictionary<string, string> causes)
    {
        await WriteValidationFixtureAsync(analysis, runContext, trustedFailedJobs);
        await WriteCauseFilesAsync(causes);
    }

    private async Task WriteCauseFilesAsync(IReadOnlyDictionary<string, string> causes)
    {
        var causesDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "ci-analysis-output", "causes")).FullName;
        foreach (var (fileName, cause) in causes)
        {
            await File.WriteAllTextAsync(Path.Combine(causesDirectory, fileName), cause);
        }
    }

    protected async Task AssertValidationRejectsMismatchedCausePresenceAsync()
    {
        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "::error::Failed-job classifications and persisted cause types do not match",
            result.Output,
            StringComparison.Ordinal);
    }

    protected async Task AssertValidationRejectsIncompatibleCauseJobAsync()
    {
        var result = await RunValidationScriptAsync(Path.Combine(_workspace.Path, "output.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "references an unknown or incompatible failed job",
            result.Output,
            StringComparison.Ordinal);
    }

    /// <summary>Returns a scenario operation&apos;s exit code and combined diagnostic output to behavioral assertions.</summary>
    protected sealed record CommandResult(int ExitCode, string Output);
}
