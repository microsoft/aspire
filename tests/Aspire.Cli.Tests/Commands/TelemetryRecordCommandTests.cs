// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting;
using Aspire.Shared.Recording;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Commands;

public class TelemetryRecordCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("1048576", 1048576L)]
    [InlineData("200MB", 200L * 1024 * 1024)]
    [InlineData("200mb", 200L * 1024 * 1024)]
    [InlineData("200M", 200L * 1024 * 1024)]
    [InlineData("1.5GB", 1536L * 1024 * 1024)]
    [InlineData("512 KB", 512L * 1024)]
    [InlineData(" 2gb ", 2L * 1024 * 1024 * 1024)]
    public void TryParseSize_ValidValues_ReturnsBytes(string value, long expected)
    {
        Assert.True(TelemetryRecordHelpers.TryParseSize(value, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("MB")]
    [InlineData("10XB")]
    [InlineData("-5MB")]
    [InlineData("0")]
    [InlineData("ten")]
    public void TryParseSize_InvalidValues_ReturnsFalse(string value)
    {
        Assert.False(TelemetryRecordHelpers.TryParseSize(value, out _));
    }

    [Fact]
    public void ApplyOtlpEnvironment_NoProtocol_UsesGrpcAndRemovesSignalOverrides()
    {
        var environment = new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4317",
            ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = "http://collector:4317/v1/traces",
            ["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = "http/protobuf",
            ["OTEL_SERVICE_NAME"] = "my-app"
        };

        TelemetryRecordHelpers.ApplyOtlpEnvironment(environment, CreateState(RecordingConstants.StatusRecording, processId: 1));

        Assert.Equal(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4317",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc",
            ["OTEL_SERVICE_NAME"] = "my-app"
        }, environment);
    }

    [Theory]
    [InlineData("http/protobuf")]
    [InlineData("http/json")]
    public void ApplyOtlpEnvironment_HttpProtocol_KeepsProtocolAndUsesHttpEndpoint(string protocol)
    {
        var environment = new Dictionary<string, string?> { ["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocol };

        TelemetryRecordHelpers.ApplyOtlpEnvironment(environment, CreateState(RecordingConstants.StatusRecording, processId: 1));

        Assert.Equal(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4318",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocol
        }, environment);
    }

    [Fact]
    public async Task RecordCommand_CommandWithDetach_ReturnsInvalidCommand()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record --detach -- dotnet test");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandWithDetach, "--detach"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_UnknownCommand_ReturnsInvalidCommand()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record -- aspire-test-command-that-does-not-exist --flag");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandNotFound, "aspire-test-command-that-does-not-exist"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_MissingCommandPath_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var missingPath = Path.Combine(workspace.WorkspaceRoot.FullName, "missing-tool");

        var (exitCode, interactionService) = await InvokeAsync(workspace, $"otel record -- \"{missingPath}\" --flag");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandNotFound, missingPath),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_JsonFormatWithoutDetach_ReturnsInvalidCommand()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record --format json");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordFormatRequiresDetach, "--format", "--detach"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_InvalidMaxSize_ReturnsInvalidCommand()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record --max-size 512KB");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordInvalidMaxSize, "512KB"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_NonEmptyOutputDirectory_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputDirectory = workspace.WorkspaceRoot.CreateSubdirectory("recording");
        var existingFile = Path.Combine(outputDirectory.FullName, "traces.jsonl");
        await File.WriteAllTextAsync(existingFile, "existing");

        var (exitCode, interactionService) = await InvokeAsync(workspace, "otel record --output recording");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordOutputExists, outputDirectory.FullName),
            Assert.Single(interactionService.DisplayedErrors));
        Assert.Equal("existing", await File.ReadAllTextAsync(existingFile));
    }

    [Fact]
    public async Task RecordCommand_OutputIsAFile_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputPath = Path.Combine(workspace.WorkspaceRoot.FullName, "recording");
        await File.WriteAllTextAsync(outputPath, "existing");

        var (exitCode, interactionService) = await InvokeAsync(workspace, "otel record --output recording");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordOutputExists, outputPath),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_EmptyOutputDirectory_IsAccepted()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        workspace.WorkspaceRoot.CreateSubdirectory("recording");

        // The test host has no dashboard bundle, so getting as far as the bundle check means the directory was accepted.
        var (exitCode, interactionService) = await InvokeAsync(workspace, "otel record --output recording");

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordBundleLayoutNotFound, "aspire otel record", "aspire setup --force"), Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_BundleNotAvailable_DisplaysError()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record");

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordBundleLayoutNotFound, "aspire otel record", "aspire setup --force"), Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task StopCommand_NoRecordings_ReportsNothingRunning()
    {
        var (exitCode, interactionService) = await InvokeAsync("otel record stop");

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(TelemetryCommandStrings.RecordStopNoneRunning, Assert.Single(interactionService.DisplayedMessages).Message);
    }

    [Fact]
    public async Task StopCommand_StaleStateFiles_AreRemoved()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => new TestInteractionService();
        });
        using var provider = services.BuildServiceProvider();

        var recordingsDirectory = TelemetryRecordHelpers.GetRecordingsDirectory(provider.GetRequiredService<CliExecutionContext>().AspireHomeDirectory.FullName);
        Directory.CreateDirectory(recordingsDirectory);
        // A recorder that was killed before it saved its output leaves a "recording" state for a process that's gone.
        var staleStatePath = Path.Combine(recordingsDirectory, "stale.json");
        RecordingStateFile.Write(staleStatePath, CreateState(RecordingConstants.StatusRecording, processId: int.MaxValue));
        // A detached recorder that finished leaves its final state behind.
        var completedStatePath = Path.Combine(recordingsDirectory, "completed.json");
        RecordingStateFile.Write(completedStatePath, CreateState(RecordingConstants.StatusCompleted, processId: int.MaxValue));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("otel record stop").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(File.Exists(staleStatePath));
        Assert.False(File.Exists(completedStatePath));
    }

    [Fact]
    public async Task StopCommand_StateFileOfRunningAttachedLauncher_IsKept()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => new TestInteractionService();
        });
        using var provider = services.BuildServiceProvider();

        var recordingsDirectory = TelemetryRecordHelpers.GetRecordingsDirectory(provider.GetRequiredService<CliExecutionContext>().AspireHomeDirectory.FullName);
        Directory.CreateDirectory(recordingsDirectory);
        // A recording started attached by a CLI that's still running (this test process): its recorder has written the
        // final status, which that CLI reads after the recorder exits. Deleting it would make that CLI report a failure.
        var ownedStatePath = Path.Combine(recordingsDirectory, "owned.json");
        var ownedState = CreateState(RecordingConstants.StatusCompleted, processId: int.MaxValue);
        ownedState.LauncherProcessId = Environment.ProcessId;
        RecordingStateFile.Write(ownedStatePath, ownedState);
        // The same, but its launcher is gone: nothing will read it.
        var orphanedStatePath = Path.Combine(recordingsDirectory, "orphaned.json");
        var orphanedState = CreateState(RecordingConstants.StatusCompleted, processId: int.MaxValue);
        orphanedState.LauncherProcessId = int.MaxValue;
        RecordingStateFile.Write(orphanedStatePath, orphanedState);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("otel record stop").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(File.Exists(ownedStatePath));
        Assert.False(File.Exists(orphanedStatePath));
    }

    [Theory]
    [InlineData("ASPIRE_DASHBOARD_PERSISTENCE_MODE", true)]
    [InlineData("ASPIRE_DASHBOARD_CONFIG_FILE_PATH", true)]
    [InlineData("DASHBOARD__OTLP__AUTHMODE", true)]
    [InlineData("dashboard__otlp__primaryapikey", true)]
    [InlineData("DOTNET_DASHBOARD_CONFIG_FILE_PATH", true)]
    [InlineData("ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL", true)]
    [InlineData("DOTNET_RESOURCE_SERVICE_ENDPOINT_URL", true)]
    [InlineData("Kestrel__Endpoints__Extra__Url", true)]
    [InlineData("ASPIRE_CLI_PID", true)]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", true)]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", true)]
    [InlineData("OTEL_EXPORTER_OTLP_HEADERS", true)]
    [InlineData("ASPIRE_DASHBOARD_TELEMETRY_OPTOUT", false)]
    [InlineData("DASHBOARD__DEBUGSESSION__TELEMETRYOPTOUT", false)]
    [InlineData("PATH", false)]
    [InlineData("OTEL_SERVICE_NAME", false)]
    public void IsRemovedFromRecorderEnvironment_DropsDashboardSettingsButKeepsTelemetryOptOuts(string name, bool expected)
    {
        Assert.Equal(expected, TelemetryRecordHelpers.IsRemovedFromRecorderEnvironment(name));
    }

    [Theory]
    [InlineData(DashboardExitCodes.AddressInUse)]
    [InlineData(DashboardExitCodes.ValidationFailure)]
    [InlineData(DashboardExitCodes.UnexpectedError)]
    [InlineData(42)]
    public void GetRecorderExitCodeMessage_NamesTheRecorder(int exitCode)
    {
        var expected = exitCode switch
        {
            DashboardExitCodes.AddressInUse => TelemetryCommandStrings.RecorderExitedAddressInUse,
            DashboardExitCodes.ValidationFailure => TelemetryCommandStrings.RecorderExitedValidationFailure,
            DashboardExitCodes.UnexpectedError => TelemetryCommandStrings.RecorderExitedUnexpectedError,
            _ => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecorderExitedWithError, exitCode)
        };

        Assert.Equal(expected, TelemetryRecordHelpers.GetRecorderExitCodeMessage(exitCode));
    }

    [Theory]
    [InlineData("curl", "curl")]
    [InlineData("/usr/local/bin/curl", "curl")]
    [InlineData("./tools/fetch.sh", "fetch.sh")]
    public void RecordedCommand_DisplayNameIsTheProgramNameWithoutArguments(string program, string expectedDisplayName)
    {
        // Arguments are expanded by the shell before the CLI sees them and can hold secrets, so they're never shown.
        var command = RecordedCommand.Create("/resolved/curl", [program, "-H", "Authorization: Bearer secret-token", "https://example.com"]);

        Assert.Equal(expectedDisplayName, command.DisplayName);
        Assert.Equal(["-H", "Authorization: Bearer secret-token", "https://example.com"], command.Arguments);
    }

    [Fact]
    public void DisplayResult_NothingReceivedFromCommand_WarnsAboutTheCommand()
    {
        var interactionService = new TestInteractionService();
        var state = CreateState(RecordingConstants.StatusCompleted, processId: 1);
        state.Statistics = new RecordingStatistics();

        Assert.True(TelemetryRecordHelpers.DisplayResult(interactionService, state, state.OutputPath, "npm", out _));

        var warning = Assert.Single(interactionService.DisplayedMessages);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingNoTelemetryFromCommand, "npm", "OTEL_EXPORTER_OTLP_*"),
            warning.Message);
    }

    [Fact]
    public void DisplayResult_NothingReceivedWithoutCommand_WarnsGenerically()
    {
        var interactionService = new TestInteractionService();
        var state = CreateState(RecordingConstants.StatusCompleted, processId: 1);
        state.Statistics = new RecordingStatistics();

        Assert.True(TelemetryRecordHelpers.DisplayResult(interactionService, state, state.OutputPath, recordedCommand: null, out _));

        Assert.Equal(TelemetryCommandStrings.RecordingNoTelemetry, Assert.Single(interactionService.DisplayedMessages).Message);
    }

    [Fact]
    public void DisplayResult_TelemetryReceived_DoesNotWarn()
    {
        var interactionService = new TestInteractionService();
        var state = CreateState(RecordingConstants.StatusCompleted, processId: 1);
        state.Statistics = new RecordingStatistics { ReceivedLogs = 1 };

        Assert.True(TelemetryRecordHelpers.DisplayResult(interactionService, state, state.OutputPath, "npm", out _));

        Assert.Single(interactionService.DisplayedSuccess);
        Assert.Empty(interactionService.DisplayedMessages);
    }

    [Theory]
    [InlineData("recording")]
    [InlineData("recording/")]
    [InlineData("./recording")]
    [InlineData("./recording//")]
    public void NormalizeOutputPath_SpellsTheSameDirectoryTheSameWay(string path)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        Assert.Equal(
            Path.Combine(workspace.WorkspaceRoot.FullName, "recording"),
            TelemetryRecordHelpers.NormalizeOutputPath(path, workspace.WorkspaceRoot.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnerOnlyDirectory_OnlyTheCurrentUserHasAccess(bool exists)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        // The state directory is under ASPIRE_HOME, which can be in a folder other users can read.
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, "recordings");
        if (exists)
        {
            Directory.CreateDirectory(path);
        }

        OwnerOnlyDirectory.Create(path);
        File.WriteAllText(Path.Combine(path, "state.json"), "{}");

        if (OperatingSystem.IsWindows())
        {
            AssertOnlyCurrentUserHasAccess(path);
            AssertOnlyCurrentUserHasAccess(Path.Combine(path, "state.json"));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void ListRecordings_ReadsStateFilesAndSkipsInvalidOnes()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot.CreateSubdirectory("recordings");
        RecordingStateFile.Write(Path.Combine(directory.FullName, "a.json"), CreateState(RecordingConstants.StatusRecording, processId: 42));
        File.WriteAllText(Path.Combine(directory.FullName, "b.json"), "not json");

        var (stateFilePath, state) = Assert.Single(TelemetryRecordHelpers.ListRecordings(directory.FullName));

        Assert.Equal(Path.Combine(directory.FullName, "a.json"), stateFilePath);
        Assert.Equal(42, state.ProcessId);
        Assert.Equal("key", state.ControlApiKey);
    }

    [Theory]
    [InlineData("otel record dotnet publish -o out")]
    [InlineData("otel record dotnet")]
    [InlineData("otel record dotnet -- publish")]
    public async Task RecordCommand_CommandWithoutSeparator_ReturnsInvalidCommand(string commandLine)
    {
        var (exitCode, interactionService) = await InvokeAsync(commandLine);

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandWithoutSeparator, "--", "aspire otel record -- dotnet test"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_CommandWithItsOwnSeparator_IsAccepted()
    {
        // The command gets past parsing: it's refused for not existing, not for where the separator is.
        var (exitCode, interactionService) = await InvokeAsync("otel record -- aspire-test-command-that-does-not-exist -- --output x");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandNotFound, "aspire-test-command-that-does-not-exist"),
            Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task RecordCommand_OutputCannotBeWritten_FailsBeforeRecording()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // A directory can't be created under a file, for any user on any platform.
        await File.WriteAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "file"), "content");

        var (exitCode, interactionService) = await InvokeAsync(workspace, "otel record --output file/recording");

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        var expectedStart = string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingFailed, Path.Combine(workspace.WorkspaceRoot.FullName, "file", "recording"), string.Empty);
        Assert.StartsWith(expectedStart, Assert.Single(interactionService.DisplayedErrors));
    }

    [Theory]
    [InlineData("recording")]
    [InlineData("missing/parent/recording")]
    [InlineData("existing")]
    public void EnsureOutputCanBeWritten_LeavesNothingBehind(string relativePath)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        workspace.WorkspaceRoot.CreateSubdirectory("existing");
        var entries = Directory.GetFileSystemEntries(workspace.WorkspaceRoot.FullName, "*", SearchOption.AllDirectories);

        TelemetryRecordHelpers.EnsureOutputCanBeWritten(Path.Combine(workspace.WorkspaceRoot.FullName, relativePath));

        Assert.Equal(entries, Directory.GetFileSystemEntries(workspace.WorkspaceRoot.FullName, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("build", new[] { "build", "build.cmd" }, "build.CMD")]
    [InlineData("build.cmd", new[] { "build.cmd" }, "build.cmd")]
    [InlineData("app.v1", new[] { "app.v1.exe" }, "app.v1.EXE")]
    [InlineData("script", new[] { "script" }, "script")]
    [InlineData("missing", new[] { "build.cmd" }, null)]
    public void FindExecutableFile_WithPathExtensions_AppliesThem(string path, string[] files, string? expected)
    {
        Assert.Equal(expected, TelemetryRecordHelpers.FindExecutableFile(path, [".EXE", ".CMD"], file => files.Contains(file, StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void FindExecutableFile_WithoutPathExtensions_ReturnsOnlyTheExactPath()
    {
        Assert.Null(TelemetryRecordHelpers.FindExecutableFile("build", pathExtensions: null, file => file == "build.cmd"));
        Assert.Equal("build", TelemetryRecordHelpers.FindExecutableFile("build", pathExtensions: null, file => file == "build"));
    }

    [Fact]
    public void CreateControlHandler_DoesNotUseAProxy()
    {
        using var handler = TelemetryRecordHelpers.CreateControlHandler();

        Assert.False(handler.UseProxy);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 1, true, false)]
    // A server error can be temporary, so it's retried. A refused key isn't.
    [InlineData(HttpStatusCode.ServiceUnavailable, 3, true, true)]
    [InlineData(HttpStatusCode.Unauthorized, 1, true, true)]
    [InlineData(HttpStatusCode.Unauthorized, 1, false, true)]
    public async Task StopLaunchedRecorderAsync_RequestRefused_SignalsTheProcess(HttpStatusCode statusCode, int expectedRequests, bool signalResult, bool expectedSignal)
    {
        var requests = 0;
        var signals = 0;
        using var handler = new MockHttpMessageHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(statusCode);
        });
        using var httpClient = new HttpClient(handler);

        var (_, isStopping) = await TelemetryRecordHelpers.StopLaunchedRecorderAsync(
            httpClient,
            CreateState(RecordingConstants.StatusRecording, processId: 1),
            requestTimeout: TimeSpan.FromMinutes(1),
            _ =>
            {
                signals++;
                return Task.FromResult(signalResult);
            },
            NullLogger.Instance).DefaultTimeout();

        Assert.Equal(expectedRequests, requests);
        Assert.Equal(expectedSignal ? 1 : 0, signals);
        Assert.Equal(signalResult, isStopping);
    }

    [Fact]
    public async Task StopLaunchedRecorderAsync_RequestTimesOutAndSignalFails_ReportsThatItIsNotStopping()
    {
        using var handler = new MockHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage();
        });
        using var httpClient = new HttpClient(handler);

        var (request, isStopping) = await TelemetryRecordHelpers.StopLaunchedRecorderAsync(
            httpClient,
            CreateState(RecordingConstants.StatusRecording, processId: 1),
            requestTimeout: TimeSpan.FromMilliseconds(1),
            _ => throw new InvalidOperationException("No signal."),
            NullLogger.Instance).DefaultTimeout();

        Assert.Equal(StopRequestOutcome.TimedOut, request.Outcome);
        Assert.False(isStopping);
    }

    [Theory]
    [InlineData(null, 9, false)]
    [InlineData(null, 10, true)]
    [InlineData(25, 34, false)]
    [InlineData(25, 35, true)]
    public void HasStalled_MeasuresFromTheLastProgress(int? progressMinute, int nowMinute, bool expected)
    {
        var state = CreateState(RecordingConstants.StatusRecording, processId: 1);
        state.SavingProgressAt = progressMinute is { } minute ? DateTimeOffset.UnixEpoch.AddMinutes(minute) : null;

        Assert.Equal(expected, TelemetryRecordHelpers.HasStalled(state, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(nowMinute), TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void DisplayResult_TelemetryRejected_WarnsEvenWhenNotTruncated()
    {
        var interactionService = new TestInteractionService();
        var state = CreateState(RecordingConstants.StatusCompleted, processId: 1);
        state.Statistics = new RecordingStatistics { ReceivedMetricPoints = 7, RejectedMetricPoints = 7 };

        Assert.True(TelemetryRecordHelpers.DisplayResult(interactionService, state, state.OutputPath, "npm", out _));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingRejected, 0, 0, 7),
            Assert.Single(interactionService.DisplayedMessages).Message);
    }

    private async Task<(int ExitCode, TestInteractionService InteractionService)> InvokeAsync(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        return await InvokeAsync(workspace, commandLine);
    }

    private async Task<(int ExitCode, TestInteractionService InteractionService)> InvokeAsync(TemporaryWorkspace workspace, string commandLine)
    {
        var interactionService = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(commandLine).InvokeAsync().DefaultTimeout();
        return (exitCode, interactionService);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyCurrentUserHasAccess(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        Assert.Equal(
            [identity.User],
            security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference));
        if (Directory.Exists(path))
        {
            Assert.True(security.AreAccessRulesProtected);
        }
    }

    private static RecordingState CreateState(string status, int processId) => new()
    {
        Status = status,
        ProcessId = processId,
        OutputPath = "/recordings/recording",
        WhenFull = "Rolling",
        MaxSizeBytes = 1024 * 1024,
        StartedAt = DateTimeOffset.UnixEpoch,
        ControlUrl = "http://127.0.0.1:1",
        ControlApiKey = "key",
        OtlpGrpcUrl = "http://localhost:4317",
        OtlpHttpUrl = "http://localhost:4318"
    };
}
