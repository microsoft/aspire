// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using Aspire.Cli.Acquisition;
using Aspire.Cli.Configuration;
using Aspire.Cli.Documentation.ApiDocs;
using Aspire.Cli.Documentation.Docs;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;

namespace Aspire.Cli.Tests;

public class ProgramTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(nameof(IDocsFetcher))]
    [InlineData(nameof(IApiDocsFetcher))]
    public void DocumentationClients_EnableResponseDecompression(string clientName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Program.AddDocumentationServices(services);
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);
        while (handler is DelegatingHandler delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler!;
        }

        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Equal(DecompressionMethods.All, socketsHandler.AutomaticDecompression);
    }

    [Theory]
    [InlineData("script")]
    [InlineData("winget")]
    [InlineData("brew")]
    [InlineData("dotnet-tool")]
    [InlineData("nix")]
    [InlineData("pr")]
    [InlineData("localhive")]
    [InlineData("npm")]
    [InlineData("mise")]
    [InlineData("unknown")]
    public void StartMainActivity_ReportsInstallSource(string source)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var fixture = new TelemetryFixture();
        if (source is not ("unknown" or "npm" or "mise"))
        {
            File.WriteAllText(Path.Combine(workspace.Path, InstallSidecarReader.SidecarFileName), $$"""{"source":"{{source}}"}""");
        }
        var environment = TestEnvironment.CreateLinux(new Dictionary<string, string?>
        {
            [NpmInstallDetection.PackageEnvironmentVariableName] = source == "npm" ? NpmInstallDetection.ExpectedPackageName : null
        });
        var processPath = source == "mise"
            ? Path.Combine(workspace.Path, "mise", "installs", "aspire", "13.5.0", "aspire")
            : Path.Combine(workspace.Path, "aspire");
        var detector = new InstallSourceDetector(
            new TestProcessPathProvider(processPath),
            CliTestHelper.CreateSidecarReader(outputHelper),
            new TestWindowsRegistryReader(),
            environment,
            NullLogger<InstallSourceDetector>.Instance);

        using var activity = Program.StartMainActivity(fixture.Telemetry, detector);

        Assert.NotNull(activity);
        Assert.Equal(TelemetryConstants.Activities.Main, activity.OperationName);
        Assert.Equal(source, activity.GetTagItem("aspire.cli.install.source"));
        Assert.Equal(Environment.ProcessId, activity.GetTagItem(TelemetryConstants.Tags.ProcessPid));
        Assert.Equal("aspire", activity.GetTagItem(TelemetryConstants.Tags.ProcessExecutableName));
        activity.Stop();
        Assert.NotNull(fixture.CapturedActivity);
        Assert.Same(activity, fixture.CapturedActivity);
        Assert.Equal(source, fixture.CapturedActivity.GetTagItem(TelemetryConstants.Tags.InstallSource));

        using var otherActivity = fixture.Telemetry.StartReportedActivity("other");
        Assert.NotNull(otherActivity);
        Assert.Null(otherActivity.GetTagItem(TelemetryConstants.Tags.InstallSource));
    }

    [Fact]
    public void StartMainActivity_DoesNotProbeWhenActivityIsNotCreated()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var fixture = new TelemetryFixture(sampleResult: ActivitySamplingResult.None);
        var detector = new InstallSourceDetector(
            new TestProcessPathProvider(Path.Combine(workspace.Path, "aspire.exe")),
            CliTestHelper.CreateSidecarReader(outputHelper),
            new TestWindowsRegistryReader
            {
                ProbeCallback = _ => throw new InvalidOperationException("No install probe should run without an activity.")
            },
            TestEnvironment.CreateWindows(),
            NullLogger<InstallSourceDetector>.Instance);

        using var activity = Program.StartMainActivity(fixture.Telemetry, detector);

        Assert.Null(activity);
    }

    [Theory]
    [InlineData("run -- --debug --log-level Warning", false, null)]
    [InlineData("run --debug -- -l Trace", true, LogLevel.Debug)]
    [InlineData("run -l Warning -- -d", false, LogLevel.Warning)]
    public void ParseLoggingOptions_OnlyInspectsCliArguments(string commandLine, bool expectedDebug, LogLevel? expectedLevel)
    {
        var result = Program.ParseLoggingOptions(commandLine.Split(' '));

        Assert.Equal(expectedDebug, result.DebugMode);
        Assert.Equal(expectedLevel, result.ConsoleLogLevel);
    }

    [Theory]
    [InlineData("run --non-interactive -- sample", true)]
    [InlineData("run --non-interactive false", false)]
    [InlineData("--non-interactive false run", false)]
    [InlineData("run --non-interactive=true", true)]
    [InlineData("run --non-interactive=false", false)]
    [InlineData("run --non-interactive:True", true)]
    [InlineData("run --non-interactive false -- --non-interactive=true", false)]
    [InlineData("run --non-interactive -- false", true)]
    [InlineData("run -- --non-interactive", false)]
    public void HasNonInteractiveOption_OnlyInspectsCliArguments(string commandLine, bool expected)
    {
        Assert.Equal(expected, Program.HasNonInteractiveOption(commandLine.Split(' ')));
    }

    [Theory]
    [InlineData("run --non-interactive false --non-interactive=true")]
    [InlineData("run --non-interactive=true --non-interactive false")]
    [InlineData("run --non-interactive=false --non-interactive")]
    [InlineData("run --non-interactive --non-interactive=false")]
    public void HasNonInteractiveOption_MatchesParserForRepeatedOptions(string commandLine)
    {
        var args = commandLine.Split(' ');
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var parseResult = provider.GetRequiredService<Aspire.Cli.Commands.RootCommand>().Parse(args);

        Assert.Equal(
            parseResult.Errors.Count == 0 && parseResult.GetValue(Aspire.Cli.Commands.RootCommand.NonInteractiveOption),
            Program.HasNonInteractiveOption(args));
    }

    [Fact]
    public void ParseLogFileOption_ReturnsNull_WhenArgsAreNull()
    {
        Assert.Null(Program.ParseLogFileOption(null));
    }

    [Theory]
    [InlineData("--log-level=Error")]
    [InlineData("--log-level:Error")]
    [InlineData("-l=Error")]
    public void ParseLoggingOptions_InlineLogLevel_SetsLogLevel(string arg)
    {
        var options = Program.ParseLoggingOptions(["ps", arg]);

        Assert.Equal(LogLevel.Error, options.ConsoleLogLevel);
    }

    [Theory]
    [InlineData("run -- --debug")]
    [InlineData("run -- -d")]
    [InlineData("run -- --log-level Error")]
    [InlineData("run -- -l=Trace")]
    [InlineData("run --log-file -- --debug")]
    [InlineData("run --log-file= -- --log-level Error")]
    public void ParseLoggingOptions_IgnoresOptionsAndValuesAfterDelimiter(string commandLine)
    {
        var options = Program.ParseLoggingOptions(commandLine.Split(' '));

        Assert.False(options.DebugMode);
        Assert.Null(options.ConsoleLogLevel);
    }

    [Fact]
    public void ParseLoggingOptions_UsesOptionsBeforeDelimiter()
    {
        var options = Program.ParseLoggingOptions(
            ["--debug", "--log-level", "Error", "--log-file", "cli.log", "run", "--", "--log-level", "Trace", "--log-file", "app.log"]);

        Assert.True(options.DebugMode);
        Assert.Equal(LogLevel.Error, options.ConsoleLogLevel);
    }

    [Theory]
    [InlineData("run --log-level Error -- --debug", false, LogLevel.Error)]
    [InlineData("run --debug -- --log-level Trace", true, LogLevel.Debug)]
    public void ParseLoggingOptions_DoesNotMixOptionsAcrossDelimiter(string commandLine, bool debugMode, LogLevel level)
    {
        var options = Program.ParseLoggingOptions(commandLine.Split(' '));

        Assert.Equal(debugMode, options.DebugMode);
        Assert.Equal(level, options.ConsoleLogLevel);
    }

    // The rows with --nologo, and the bare --version row, use the exact command lines the VS Code extension runs.
    // It runs ps on a timer and probes the CLI with --version before each ps run. It runs the others when needed rather than on a timer.
    [Theory]
    [InlineData("ps", CliExitCodes.Success, true)]
    [InlineData("ps --format json --nologo", CliExitCodes.Success, true)]
    [InlineData("describe", CliExitCodes.Success, true)]
    [InlineData("describe --format json --nologo --apphost App.AppHost.csproj --apphost-pid 1234", CliExitCodes.Success, true)]
    [InlineData("ls --format json --nologo", CliExitCodes.Success, true)]
    [InlineData("ls --format json --stream --nologo", CliExitCodes.Success, true)]
    [InlineData("extension get-apphosts --nologo", CliExitCodes.Success, true)]
    [InlineData("config info --json --nologo", CliExitCodes.Success, true)]
    [InlineData("--version", CliExitCodes.Success, true)]
    [InlineData("extension get-apphosts", CliExitCodes.FailedToFindProject, false)]
    [InlineData("config list", CliExitCodes.Success, false)]
    [InlineData("ps", CliExitCodes.FailedToFindProject, false)]
    [InlineData("ps --follow", CliExitCodes.Success, false)]
    [InlineData("describe --follow", CliExitCodes.Success, false)]
    [InlineData("ps --debug", CliExitCodes.Success, false)]
    [InlineData("ps -d", CliExitCodes.Success, false)]
    [InlineData("ps --log-level Debug", CliExitCodes.Success, false)]
    [InlineData("ps --log-level=Debug", CliExitCodes.Success, false)]
    [InlineData("ps --log-level:Debug", CliExitCodes.Success, false)]
    [InlineData("ps -l Debug", CliExitCodes.Success, false)]
    [InlineData("ps --log-file cli.log", CliExitCodes.Success, false)]
    [InlineData("ps --log-file=cli.log", CliExitCodes.Success, false)]
    [InlineData("ps --capture-profile", CliExitCodes.Success, false)]
    [InlineData("run", CliExitCodes.Success, false)]
    public void ShouldDiscardLogOnSuccess_OnlyForCleanOneShotQueries(string commandLine, int exitCode, bool expected)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var parseResult = provider.GetRequiredService<Aspire.Cli.Commands.RootCommand>().Parse(commandLine.Split(' '));

        Assert.Empty(parseResult.Errors);
        Assert.Equal(expected, Program.ShouldDiscardLogOnSuccess(exitCode, cancellationRequested: false, parseResult));
    }

    [Theory]
    [InlineData("ps")]
    [InlineData("describe")]
    public void ShouldDiscardLogOnSuccess_KeepsLog_WhenCancelledWithSuccessExitCode(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var parseResult = provider.GetRequiredService<Aspire.Cli.Commands.RootCommand>().Parse(commandLine.Split(' '));

        Assert.Empty(parseResult.Errors);
        Assert.False(Program.ShouldDiscardLogOnSuccess(CliExitCodes.Success, cancellationRequested: true, parseResult));
    }

    [Theory]
    [InlineData("--version ps")]
    [InlineData("--version --log-level bogus")]
    [InlineData("--version --log-file")]
    public void ShouldDiscardLogOnSuccess_KeepsLog_WhenVersionActionRunsWithParseErrors(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var parseResult = provider.GetRequiredService<Aspire.Cli.Commands.RootCommand>().Parse(commandLine.Split(' '));

        // `--version` reports an error when combined with another option or a subcommand, but its action still
        // runs and succeeds. The `ps` row passes no diagnostic option, so only the error check keeps its log.
        Assert.IsType<Aspire.Cli.Commands.IdentityVersionAction>(parseResult.Action);
        Assert.NotEmpty(parseResult.Errors);
        Assert.False(Program.ShouldDiscardLogOnSuccess(CliExitCodes.Success, cancellationRequested: false, parseResult));
    }

    [Fact]
    public void ShouldDiscardLogOnSuccess_KeepsLog_WhenVersionActionRunsWithUnmatchedTokens()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var parseResult = provider.GetRequiredService<Aspire.Cli.Commands.RootCommand>().Parse(["--version", "stray"]);

        // `--version` clears the error for an unrecognized token, so only the unmatched token shows the mistyped command.
        Assert.IsType<Aspire.Cli.Commands.IdentityVersionAction>(parseResult.Action);
        Assert.Empty(parseResult.Errors);
        Assert.Equal(["stray"], parseResult.UnmatchedTokens);
        Assert.False(Program.ShouldDiscardLogOnSuccess(CliExitCodes.Success, cancellationRequested: false, parseResult));
    }

    [Fact]
    public void ParseLogFileOption_DoesNotUseDelimiterAsValue()
    {
        var result = Program.ParseLogFileOption(["run", "--log-file", "--", "app-argument"]);

        Assert.Null(result);
    }

    [Fact]
    public void BuildAnsiConsole_DoesNotReenablePlaygroundFormatting_WhenHostDisablesAnsi()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPIRE_PLAYGROUND"] = "true"
        }).Build());
        services.AddSingleton<ICliHostEnvironment>(new TestCliHostEnvironment(supportsAnsi: false, supportsInteractiveOutput: false));

        using var serviceProvider = services.BuildServiceProvider();
        var writer = new StringWriter(new StringBuilder());
        var buildAnsiConsole = typeof(Program).GetMethod("BuildAnsiConsole", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(buildAnsiConsole);

        var ansiConsole = Assert.IsAssignableFrom<Spectre.Console.IAnsiConsole>(buildAnsiConsole.Invoke(null, [serviceProvider, writer]));

        ansiConsole.MarkupLine("[red]hello[/]");

        var output = writer.ToString();
        Assert.Contains("hello", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", output, StringComparison.Ordinal);
    }

    [Fact]
    public void AcquireBundleLeaseFromEnvironment_HoldsLeaseWhenBundleVersionDirectoryIsSet()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var versionDirectory = workspace.CreateDirectory("version");

        {
            using var result = RemoteExecutor.Invoke(static versionDirectory =>
            {
                Environment.SetEnvironmentVariable(BundleDiscovery.BundleVersionDirectoryEnvVar, versionDirectory);

                using var lease = Program.AcquireBundleLeaseFromEnvironment(["run"]);

                Assert.NotNull(lease);
                Assert.True(BundleVersionLease.HasActiveLease(versionDirectory));
            }, versionDirectory.FullName);
        }

        Assert.False(BundleVersionLease.HasActiveLease(versionDirectory.FullName));
    }

    [Fact]
    public void WarnIfGlobalSettingsContainAppHostPath_WritesWarning_WhenGlobalConfigHasAppHostPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var settingsPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(settingsPath, """{ "appHost": { "path": "AppHost.csproj" } }""");
        var errorWriter = new TestStartupErrorWriter();

        Program.WarnIfGlobalSettingsContainAppHostPath(new FileInfo(settingsPath), errorWriter);

        Assert.Empty(errorWriter.Lines);
        var line = Assert.Single(errorWriter.MarkupLines);
        Assert.DoesNotContain("[yellow]", line, StringComparison.Ordinal);
        Assert.Contains(settingsPath, line, StringComparison.Ordinal);
        Assert.Contains("appHost.path", line, StringComparison.Ordinal);
    }

    [Fact]
    public void WarnIfGlobalSettingsContainAppHostPath_DoesNotWarn_WhenGlobalConfigHasNoAppHostPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var settingsPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(settingsPath, """{ "channel": "daily" }""");
        var errorWriter = new TestStartupErrorWriter();

        Program.WarnIfGlobalSettingsContainAppHostPath(new FileInfo(settingsPath), errorWriter);

        Assert.Empty(errorWriter.Lines);
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("""{ "appHost": { "path": "AppHost.csproj" }""")]
    public void WarnIfGlobalSettingsContainAppHostPath_DoesNotWarn_WhenGlobalConfigCannotBeLoaded(string content)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var settingsPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(settingsPath, content);
        var errorWriter = new TestStartupErrorWriter();

        Program.WarnIfGlobalSettingsContainAppHostPath(new FileInfo(settingsPath), errorWriter);

        Assert.Empty(errorWriter.Lines);
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Fact]
    public async Task ExportProfileCaptureAsync_UsesUncancelledTokenAndPreservesCommandExitCode()
    {
        var flushed = false;
        var exportTokenCancelled = true;
        var errorWriter = new TestStartupErrorWriter();

        var exitCode = await Program.ExportProfileCaptureAsync(
            () =>
            {
                flushed = true;
                return Task.CompletedTask;
            },
            token =>
            {
                exportTokenCancelled = token.IsCancellationRequested;
                return Task.FromResult(CliExitCodes.Success);
            },
            CliExitCodes.Success,
            NullLogger.Instance,
            errorWriter);

        Assert.True(flushed);
        Assert.False(exportTokenCancelled);
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(errorWriter.Lines);
    }

    [Fact]
    public async Task ExportProfileCaptureAsync_ReturnsExportExitCode_WhenCommandSucceededAndExportFailed()
    {
        var errorWriter = new TestStartupErrorWriter();

        var exitCode = await Program.ExportProfileCaptureAsync(
            () => Task.CompletedTask,
            _ => Task.FromResult(CliExitCodes.DashboardFailure),
            CliExitCodes.Success,
            NullLogger.Instance,
            errorWriter);

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
    }

    [Fact]
    public async Task ExportProfileCaptureAsync_PreservesNonZeroCommandExitCode_WhenExportThrows()
    {
        var errorWriter = new TestStartupErrorWriter();

        var exitCode = await Program.ExportProfileCaptureAsync(
            () => Task.CompletedTask,
            _ => throw new InvalidOperationException("export failed"),
            CliExitCodes.Cancelled,
            NullLogger.Instance,
            errorWriter);

        Assert.Equal(CliExitCodes.Cancelled, exitCode);
        Assert.Contains("export failed", Assert.Single(errorWriter.Lines), StringComparison.Ordinal);
    }
}
