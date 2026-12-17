// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailureWorkflowCommandsTests
{
    [Theory]
    [InlineData("Required command was not provided.")]
    [InlineData("Unrecognized command or argument 'prepare'.", "prepare")]
    [InlineData("Unrecognized command or argument '--version'.", "--version")]
    [InlineData("Required argument missing for option: '--analysis-dir'.", "validate", "--analysis-dir")]
    [InlineData("Required argument missing for option: '--analysis-dir'.", "publish", "--analysis-dir")]
    [InlineData("Unrecognized command or argument '--analysis-dir'.", "collect", "--analysis-dir", "analysis")]
    [InlineData("Unrecognized command or argument '--scripts-dir'.", "validate", "--scripts-dir")]
    [InlineData("Unrecognized command or argument '--unexpected'.", "validate", "--unexpected", "value")]
    [InlineData("Unrecognized command or argument 'extra'.", "validate", "extra")]
    [InlineData("Unrecognized command or argument 'extra'.", "collect", "--working-dir", "one", "extra")]
    [InlineData("Required argument missing for option: '--working-dir'.", "collect", "--working-dir")]
    [InlineData("Required argument missing for option: '--working-dir'.", "publish", "--working-dir")]
    [InlineData("Required argument missing for option: '--history-dir'.", "publish", "--history-dir")]
    [InlineData("Required argument missing for option: '--repo'.", "publish", "--repo")]
    [InlineData("Required argument missing for option: '--observed-at'.", "publish", "--observed-at")]
    [InlineData("Required argument missing for option: '--repo'.", "collect", "--repo")]
    [InlineData("Option '--repo' is required.", "publish", "--analysis-dir", "analysis")]
    [InlineData("Option '--analysis-dir' is required.", "validate", "--repo", "microsoft/aspire")]
    [InlineData("Unrecognized command or argument '--history-dir'.", "collect", "--history-dir", "memory")]
    [InlineData("Unrecognized command or argument '--history-dir'.", "validate", "--history-dir", "memory")]
    [InlineData("Unrecognized command or argument '--observed-at'.", "collect", "--observed-at", "now")]
    [InlineData("Unrecognized command or argument '--observed-at'.", "validate", "--observed-at", "now")]
    [InlineData("expects a single argument", "collect", "--working-dir", "one", "--working-dir", "two")]
    [InlineData("Unrecognized command or argument '--scripts-dir'.", "validate", "--scripts-dir", "one", "--scripts-dir", "one")]
    [InlineData("expects a single argument", "publish", "--history-dir", "one", "--history-dir", "two")]
    [InlineData("expects a single argument", "publish", "--repo", "one", "--repo", "two")]
    [InlineData("expects a single argument", "publish", "--observed-at", "one", "--observed-at", "two")]
    [InlineData("expects a single argument", "publish", "--repo=one", "--repo=two")]
    [InlineData("may only be specified once", "publish", "--repo", "one", "--repo")]
    [InlineData("expects a single argument", "validate", "--analysis-dir", "one", "--analysis-dir", "two")]
    [InlineData("expects a single argument", "publish", "--analysis-dir=one", "--analysis-dir=two")]
    [InlineData("may only be specified once", "publish", "--analysis-dir", "one", "--analysis-dir")]
    public async Task AnalysisValidatorRejectsInvalidCommand(string diagnostic, params string[] arguments)
    {
        var result = await RunCommandAsync(arguments);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(diagnostic, result.Output, StringComparison.Ordinal);
        Assert.False(result.Output.Contains("ANALYSIS_DIR", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData()]
    [InlineData("collect")]
    [InlineData("replay")]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandHelpDoesNotExecuteActions(params string[] command)
    {
        var result = await RunCommandAsync([.. command, "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Output, StringComparison.Ordinal);
        Assert.Contains("--help", result.Output, StringComparison.Ordinal);
        if (command.Length == 1)
        {
            Assert.Equal(command[0] is "validate" or "publish", result.Output.Contains("--analysis-dir", StringComparison.Ordinal));
            Assert.Equal(command[0] != "replay", result.Output.Contains("--repo", StringComparison.Ordinal));
        }
        Assert.False(result.Output.Contains("::error::", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Fact]
    public async Task AnalysisCommandProcessReportsParseErrorsAndHelpWithoutExecutingActions()
    {
        var invalid = await RunCommandProcessAsync(["validate", "--analysis-dir"]);

        Assert.Equal(2, invalid.ExitCode);
        Assert.Contains("Required argument missing for option: '--analysis-dir'.", invalid.Output, StringComparison.Ordinal);
        Assert.Contains("Usage:", invalid.Output, StringComparison.Ordinal);

        var help = await RunCommandProcessAsync(["validate", "--help"]);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("Usage:", help.Output, StringComparison.Ordinal);
        Assert.Contains("--repo", help.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData("collect")]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandHelpDoesNotResolveInvalidDirectory(string command)
    {
        var result = await RunCommandAsync([command, "--working-dir", "", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData("collect")]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandRejectsInvalidDirectoryWithoutStackTrace(string command)
    {
        string[] repositoryArguments = command is "validate" or "publish" ? ["--repo", "microsoft/aspire"] : [];
        string[] arguments = command == "collect"
            ? [command, "--working-dir", "", "--repo", "microsoft/aspire", "--run-id", "123"]
            : [command, "--working-dir", "", "--analysis-dir", "analysis", "--evidence-dir", EvidenceDirectory, .. repositoryArguments];
        var result = await RunCommandAsync(arguments);

        Assert.Equal(1, result.ExitCode);
        var line = Assert.Single(result.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("::error::Invalid path:", line, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Fact]
    public async Task PreparationIgnoresRepositoryEnvironmentWithoutExplicitRepository()
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":123,"name":"Build"}]""",
            testEvidenceState: "not-applicable");
        AnalyzeCiFailureFixtures.Write(_workspace.Path);

        var result = await RunCommandAsync(
            ["replay", "--evidence-dir", EvidenceDirectory],
            new Dictionary<string, string>
            {
                ["REPO"] = "invalid-ambient-repository",
                ["GITHUB_REPOSITORY"] = "invalid-ambient-repository",
            });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(ReplayDirectory, "analysis-summary.md")));
    }

    [Theory]
    [InlineData("REPO")]
    [InlineData("GITHUB_REPOSITORY")]
    public async Task PublicationRequiresExplicitRepositoryAtCommandBoundary(string variable)
    {
        var result = await RunCommandAsync(
            ["publish", "--analysis-dir", "analysis", "--evidence-dir", EvidenceDirectory],
            new Dictionary<string, string> { [variable] = "microsoft/aspire" });

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Option '--repo' is required.", result.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Fact]
    public async Task PreparationRejectsExplicitEmptyRepository()
    {
        var result = await RunCommandAsync(["collect", "--repo", "", "--run-id", "123"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["::error::Resolving workflow run and pull request failed: Invalid analysis repository"], GetWorkflowCommandLines(result.Output));
        Assert.True(File.Exists(Path.Combine(EvidenceDirectory, "collection-outcome.json")));
    }

    [Fact]
    public async Task AnalysisCommandDoesNotExpandResponseFiles()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "arguments.rsp"), "collect");

        var result = await RunCommandProcessAsync(["@arguments.rsp"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unrecognized command or argument '@arguments.rsp'.", result.Output, StringComparison.Ordinal);
        Assert.Equal(["arguments.rsp"], Directory.GetFileSystemEntries(_workspace.Path).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AnalysisCommandRejectsRemovedScriptsDirectoryWithoutReadingResponseFiles()
    {
        var result = await RunCommandAsync(["validate", "--scripts-dir", "@missing.rsp", "--analysis-dir", ""]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unrecognized command or argument '--scripts-dir'.", result.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisValidatorRequiresAnalysisDirectoryAtCommandBoundary(string command)
    {
        var result = await RunCommandAsync(
            [command, "--repo", "microsoft/aspire", "--evidence-dir", EvidenceDirectory],
            new Dictionary<string, string> { ["ANALYSIS_DIR"] = Path.Combine(_workspace.Path, "ambient-analysis") });

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--analysis-dir", result.Output, StringComparison.Ordinal);
        Assert.Contains("required", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.Output.Contains("::error::", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandRequiresNonemptyAnalysisDirectory(string command)
    {
        string[] repositoryArguments = ["--repo", "microsoft/aspire"];
        var result = await RunCommandAsync(
            [command, "--analysis-dir", "", "--evidence-dir", EvidenceDirectory, .. repositoryArguments],
            new Dictionary<string, string> { ["ANALYSIS_DIR"] = Path.Combine(_workspace.Path, "ambient-analysis") });

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("::error::--analysis-dir must not be empty\n", result.Output.ReplaceLineEndings("\n"));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandHelpDoesNotResolveInvalidAnalysisDirectory(string command)
    {
        var result = await RunCommandAsync([command, "--analysis-dir", "", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Output, StringComparison.Ordinal);
        Assert.Contains("--analysis-dir", result.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnalysisCommandUsesExplicitAnalysisDirectoryRatherThanEnvironment(bool absolute)
    {
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"code-issue","pr":null,"failed_jobs":[{"id":123,"classification":"code-issue"}],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":""}""",
            """[{"id":123,"name":"Build"}]""");
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var workingDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "working directory")).FullName;
        Directory.CreateDirectory(Path.Combine(workingDirectory, "ci-failure-analysis"));
        Directory.Move(EvidenceDirectory, Path.Combine(workingDirectory, "ci-failure-analysis/evidence"));
        var analysisDirectory = Path.Combine(workingDirectory, "downloaded proposal");
        Directory.Move(Path.Combine(_workspace.Path, "ci-analysis-output"), analysisDirectory);
        var ambientDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "ambient-analysis")).FullName;
        var ambientFile = Path.Combine(ambientDirectory, "analysis-result.json");
        await File.WriteAllTextAsync(ambientFile, "This ambient proposal must not be read.");

        var result = await RunCommandAsync(
            ["validate", "--repo", "microsoft/aspire", "--working-dir", workingDirectory,
                "--evidence-dir", Path.Combine(workingDirectory, "ci-failure-analysis/evidence"),
                "--analysis-dir", absolute ? analysisDirectory : "downloaded proposal"],
            new Dictionary<string, string> { ["ANALYSIS_DIR"] = ambientDirectory });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal("This ambient proposal must not be read.", await File.ReadAllTextAsync(ambientFile));
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("publish")]
    public async Task AnalysisCommandRejectsAnalysisFilePathWithoutStackTrace(string command)
    {
        var path = Path.Combine(_workspace.Path, "not-a-directory");
        await File.WriteAllTextAsync(path, "untouched");

        string[] repositoryArguments = ["--repo", "microsoft/aspire"];
        var result = await RunCommandAsync([command, "--analysis-dir", path, "--evidence-dir", EvidenceDirectory, .. repositoryArguments]);

        Assert.Equal(1, result.ExitCode);
        Assert.Single(GetWorkflowCommandLines(result.Output));
        Assert.Equal(
            new[] { "not-a-directory" },
            Directory.GetFileSystemEntries(_workspace.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("untouched", await File.ReadAllTextAsync(path));
    }
}
