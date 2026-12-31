// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;
using Aspire.Cli.Processes;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using StreamJsonRpc;

namespace Aspire.Cli.Tests.Commands;

public class PsCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PsCommand_RetainsLogFileOnlyWhenOrphansAreCollected(bool stopSucceeds, bool expectedExists)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var socketPath = Path.Combine(workspace.WorkspaceRoot.FullName, "orphan.sock");
        File.WriteAllText(socketPath, string.Empty);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection(socketPath, new TestAppHostAuxiliaryBackchannel
        {
            SocketPath = socketPath,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 4242,
                CliProcessId = Environment.ProcessId,
                // A mismatched stable start time marks the launching CLI as gone, so the AppHost is orphaned.
                CliStableStartedAt = DateTimeOffset.FromUnixTimeMilliseconds(1)
            }
        });
        var stopper = new TestAppHostStopper { DefaultResult = stopSucceeds };
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(Path.Combine(workspace.WorkspaceRoot.FullName, "logs"), TimeProvider.System);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = new TestOutputTextWriter(outputHelper);
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        services.AddSingleton<IAppHostStopper>(stopper);
        services.AddSingleton(_ => new FileLoggerProvider(logFilePath, logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true));

        using (var provider = services.BuildServiceProvider())
        {
            var exitCode = await provider.GetRequiredService<RootCommand>().Parse("ps --format json").InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.Single(stopper.StopRequests);
            var fileLoggerProvider = provider.GetRequiredService<FileLoggerProvider>();
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
        }

        Assert.Equal(expectedExists, File.Exists(logFilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PsCommand_RetainsLogAfterSuccessfulRunOnlyIfExtensionFlushTimesOut(bool timeout)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            }
        });
        var logsDirectory = Path.Combine(workspace.Path, "logs");
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var clock = new SignalingFakeTimeProvider(TimeSpan.FromSeconds(10));
        var releaseDisplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backchannel = new TestExtensionBackchannel
        {
            DisplayMessageAsyncCallback = (_, _) => releaseDisplay.Task
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = new TestOutputTextWriter(outputHelper);
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.TimeProvider = clock;
            if (timeout)
            {
                options.InteractionServiceFactory = sp =>
                {
                    var console = new ConsoleInteractionService(
                        sp.GetRequiredService<ConsoleEnvironment>(), sp.GetRequiredService<CliExecutionContext>(),
                        sp.GetRequiredService<ICliHostEnvironment>(), sp.GetRequiredService<IProcessPathProvider>(),
                        sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<ConsoleLogBufferContext>(),
                        sp.GetRequiredService<FileLoggerProvider>(), clock);
                    return new ExtensionInteractionService(console, backchannel, extensionPromptEnabled: false, NullLogger<ExtensionInteractionService>.Instance);
                };
            }
        });
        services.AddSingleton(_ => new FileLoggerProvider(logFilePath, logsDirectory, new TestStartupErrorWriter(), isAutomaticLog: true));

        // Route logs through the file provider at the CLI's default Debug level, so any warning, error, or
        // exception the command logs keeps the file.
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<FileLoggerProvider>());
        services.AddLogging(builder => builder.AddFilter<FileLoggerProvider>(null, LogLevel.Debug));

        FileLoggerProvider fileLoggerProvider;
        using (var provider = services.BuildServiceProvider())
        {
            // Use the exact command line the VS Code extension polls.
            var parseResult = provider.GetRequiredService<RootCommand>().Parse("ps --format json --nologo");
            var interaction = provider.GetRequiredService<IInteractionService>();
            if (timeout)
            {
                interaction.DisplayMessage(KnownEmojis.Information, "Queued extension message");
            }

            var pendingRun = parseResult.InvokeAsync();
            int exitCode;
            try
            {
                if (timeout)
                {
                    await clock.TimerCreated.Task.DefaultTimeout();
                    clock.Advance(TimeSpan.FromSeconds(10));
                }

                exitCode = await pendingRun.DefaultTimeout();
            }
            finally
            {
                releaseDisplay.TrySetResult();
                if (interaction is IExtensionInteractionService extension)
                {
                    await extension.FlushAsync().DefaultTimeout();
                }
            }

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.True(Program.ShouldDiscardLogOnSuccess(exitCode, cancellationRequested: false, parseResult));
            fileLoggerProvider = provider.GetRequiredService<FileLoggerProvider>();
        }

        Assert.True(File.Exists(logFilePath));
        Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
        Assert.Equal(timeout, File.Exists(logFilePath));
        Assert.Equal(timeout, File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
        if (timeout)
        {
            Assert.Contains("Timed out after 10s flushing output to the VS Code extension.", File.ReadAllText(logFilePath));
        }
    }

    [Theory]
    [InlineData(AppHostDisplayStatus.Running, "[green]running[/]")]
    [InlineData(AppHostDisplayStatus.Stopped, "[red]stopped[/]")]
    [InlineData("unknown[status]", "unknown[[status]]")]
    public void GetStatusMarkup_ReturnsExpectedMarkup(string status, string expectedMarkup)
    {
        Assert.Equal(expectedMarkup, PsCommand.GetStatusMarkup(status));
    }

    [Fact]
    public async Task PsCommand_Help_Works()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task PsCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // ps should succeed even with no running AppHosts (just shows empty list)
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("Json")]
    [InlineData("JSON")]
    public async Task PsCommand_FormatOption_IsCaseInsensitive(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"ps --format {format}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("table")]
    [InlineData("Table")]
    [InlineData("TABLE")]
    public async Task PsCommand_FormatOption_AcceptsTable(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"ps --format {format}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task PsCommand_FormatOption_RejectsInvalidValue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format invalid");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--output default")]
    [InlineData("--output=DEFAULT")]
    public async Task PsCommand_JsonFormat_ReturnsValidJson(string outputOption)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection1 = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                // `ps` stops AppHosts whose launching CLI is gone, using the real process stopper. Use a live CLI PID
                // so it never kills whatever process happens to own the fake AppHost PID.
                CliProcessId = Environment.ProcessId
            },
            DashboardUrlsState = new DashboardUrlsState
            {
                BaseUrlWithLoginToken = "http://localhost:18888/login?t=abc123"
            }
        };
        var connection2 = new TestAppHostAuxiliaryBackchannel
        {
            SocketPath = "/tmp/test2.sock",
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App2", "App2.AppHost.csproj"),
                ProcessId = 9012
            }
        };
        monitor.AddConnection("socket.hash1", connection1);
        monitor.AddConnection("socket.hash2", connection2);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"ps --format json {outputOption}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);

        var appHosts = JsonSerializer.Deserialize(jsonOutput, PsCommandJsonContext.RelaxedEscaping.ListAppHostDisplayInfo);
        Assert.NotNull(appHosts);

        Assert.Collection(appHosts.OrderBy(a => a.AppHostPid),
            first =>
            {
                Assert.EndsWith("App1.AppHost.csproj", first.AppHostPath);
                Assert.Equal(1234, first.AppHostPid);
                Assert.Equal(Environment.ProcessId, first.CliPid);
                Assert.Equal("http://localhost:18888/login?t=abc123", first.DashboardUrl);
            },
            second =>
            {
                Assert.EndsWith("App2.AppHost.csproj", second.AppHostPath);
                Assert.Equal(9012, second.AppHostPid);
                Assert.Null(second.CliPid);
                Assert.Null(second.DashboardUrl);
            });
    }

    [Theory]
    [InlineData("9.9.9", "9.9.9")]
    [InlineData("13.2.4", "13.2.4")]
    [InlineData("13.3.0-pr.16502.g809f606f", "13.3.0-pr.16502.g809f606f")]
    [InlineData("13.2.4-preview.1", "13.2.4-preview.1")]
    public async Task PsCommand_JsonFormat_DisplaysSdkVersionFromV2AppHostInfo(string sdkVersion, string expectedSdkVersion)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);
        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj");
        using var server = TestAppHostBackchannelServer.Start(appHostPath, processId: 1234, sdkVersion: sdkVersion);
        using var connection = await server.ConnectAsync().DefaultTimeout();

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        Assert.Equal(1, document.RootElement.GetArrayLength());
        Assert.Equal(expectedSdkVersion, document.RootElement[0].GetProperty("sdkVersion").GetString());
    }

    [Fact]
    public async Task PsCommand_JsonFormat_UsesNullSdkVersionWhenUnknown()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        Assert.Equal(1, document.RootElement.GetArrayLength());
        Assert.True(document.RootElement[0].TryGetProperty("sdkVersion", out var sdkVersion));
        Assert.Equal(JsonValueKind.Null, sdkVersion.ValueKind);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_DoesNotFetchSdkVersionFromV1Connection()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            SupportsV2 = false,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            },
            AppHostInfoResponse = new GetAppHostInfoResponse
            {
                Pid = "1234",
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                AspireHostVersion = "9.9.9"
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        Assert.Equal(1, document.RootElement.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, document.RootElement[0].GetProperty("sdkVersion").ValueKind);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_ReturnsAnonymousDashboardUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            },
            DashboardUrlsState = new DashboardUrlsState
            {
                BaseUrlWithLoginToken = "http://localhost:18888"
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);

        var appHosts = JsonSerializer.Deserialize(jsonOutput, PsCommandJsonContext.RelaxedEscaping.ListAppHostDisplayInfo);
        Assert.NotNull(appHosts);
        Assert.Single(appHosts);
        Assert.Equal("http://localhost:18888", appHosts[0].DashboardUrl);
    }

    [Fact]
    public async Task PsCommand_TableFormat_IncludesDashboardLoginTokenInDisplayedUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                // `ps` stops AppHosts whose launching CLI is gone, using the real process stopper. Use a live CLI PID
                // so it never kills whatever process happens to own the fake AppHost PID.
                CliProcessId = Environment.ProcessId
            },
            DashboardUrlsState = new DashboardUrlsState
            {
                BaseUrlWithLoginToken = "http://localhost:18888/login?t=abc123"
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.DisableAnsi = true;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var output = string.Join(Environment.NewLine, textWriter.Logs);
        var normalizedOutput = output.Replace(Environment.NewLine, string.Empty, StringComparison.Ordinal);
        var expectedDashboardUrl = new Uri("http://localhost:18888/login?t=abc123").AbsoluteUri;
        Assert.Contains(expectedDashboardUrl, normalizedOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PsCommand_TableFormat_IncludesSdkVersionFromV2AppHostInfo()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);
        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj");
        using var server = TestAppHostBackchannelServer.Start(appHostPath, processId: 1234, sdkVersion: "13.2.4.0");
        using var connection = await server.ConnectAsync().DefaultTimeout();

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.DisableAnsi = true;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var output = string.Join(Environment.NewLine, textWriter.Logs);
        var normalizedOutput = output.Replace(Environment.NewLine, string.Empty, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\s*[│|]\s*AppHost\s*[│|]", output);
        Assert.Contains("SDK", normalizedOutput, StringComparison.Ordinal);
        Assert.Contains("13.2.4.0", normalizedOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PsCommand_TableFormat_DisplaysDashWhenSdkVersionIsUnavailable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);
        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj");

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            SupportsV2 = false,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = 1234
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.DisableAnsi = true;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var output = string.Join(Environment.NewLine, textWriter.Logs);
        Assert.Contains("SDK", output, StringComparison.Ordinal);
        Assert.Contains(" - ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_NoResults_WritesEmptyArrayToStdout()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var json = string.Join(string.Empty, textWriter.Logs);
        var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.Equal(0, document.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task PsCommand_JsonFormat_DoesNotShowScanningStatus()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            }
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(interactionService.ShownStatuses);
        var (json, consoleOverride) = Assert.Single(interactionService.DisplayedRawText);
        Assert.Equal(ConsoleOutput.Standard, consoleOverride);
        var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
    }

    [Fact]
    public async Task PsCommand_FollowJsonFormat_ReturnsSuccessWhenOutputCloses()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var interactionService = new TestInteractionService
        {
            DisplayRawTextCallback = _ => throw new IOException("Broken pipe")
        };
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                CliProcessId = 5678
            }
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json --follow");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Single(interactionService.DisplayedRawText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PsCommand_FollowJsonFormat_IgnoresExpectedDisconnectsAndLogsUnexpectedRpcFailures(bool expectedDisconnect)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var cancellationTokenSource = new CancellationTokenSource();
        var textWriter = new TestOutputTextWriter(outputHelper, _ => cancellationTokenSource.Cancel());
        var logger = new FakeLogger<PsCommand>();
        Exception rpcException = expectedDisconnect
            ? new ConnectionLostException("AppHost disconnected.")
            : new InvalidOperationException("Unexpected RPC failure.");
        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj");
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = 1234
            },
            GetAppHostInfoV2Handler = _ => Task.FromException<GetAppHostInfoResponse?>(rpcException),
            GetDashboardUrlsHandler = _ => Task.FromException<DashboardUrlsState?>(rpcException)
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        services.AddSingleton<ILogger<PsCommand>>(logger);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("ps --format json --follow")
            .InvokeAsync(cancellationToken: cancellationTokenSource.Token).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(Assert.Single(textWriter.Logs), PsCommandJsonContext.RelaxedEscaping.AppHostDisplayInfo);
        Assert.NotNull(output);
        Assert.Equal(appHostPath, output.AppHostPath);
        Assert.Equal(AppHostDisplayStatus.Running, output.Status);
        Assert.Null(output.SdkVersion);
        Assert.Null(output.DashboardUrl);

        var logs = logger.Collector.GetSnapshot();
        if (expectedDisconnect)
        {
            Assert.Empty(logs);
        }
        else
        {
            Assert.Collection(logs,
                sdkLog =>
                {
                    Assert.Equal(LogLevel.Debug, sdkLog.Level);
                    Assert.Equal($"Failed to get AppHost SDK version for {appHostPath}", sdkLog.Message);
                    Assert.Same(rpcException, sdkLog.Exception);
                },
                dashboardLog =>
                {
                    Assert.Equal(LogLevel.Debug, dashboardLog.Level);
                    Assert.Equal($"Failed to get dashboard URL for {appHostPath}", dashboardLog.Message);
                    Assert.Same(rpcException, dashboardLog.Exception);
                });
        }
    }

    [Fact]
    public async Task PsCommand_Follow_ExitsWhenLauncherDiesBeforeAnyOutput()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            // No AppHost is ever discovered, so the follower idles without writing anything. That is the
            // state where a force-killed launcher used to leave the process parked forever.
            WatchConnectionsHandler = cancellationToken => IdleConnectionsAsync(cancellationToken)
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        // A launcher that has already exited: the watchdog probes it immediately.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateExitedEnvironment());
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("ps --format json --follow")
            .InvokeAsync()
            .DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task PsCommand_Follow_ExitsWhenLauncherStartTimeDoesNotMatchLiveProcess()
    {
        // Guards the PID-reuse check that ASPIRE_CLI_PARENT_STARTED feeds. The launcher PID is alive, but
        // its stamped start time is wrong, which is exactly what a recycled PID looks like - and exactly
        // what a start time derived from Date.now()/process.uptime() looks like after a Linux suspend.
        // The follower must treat the launcher as gone instead of streaming forever at a stranger.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            WatchConnectionsHandler = cancellationToken => IdleConnectionsAsync(cancellationToken)
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var launcher = new TestLauncher();
        // Far enough from the real start time that the one-second identity tolerance cannot absorb it.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(launcher.Id, startTimeUnixSeconds: launcher.StartTimeUnixSeconds - 10));
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("ps --format json --follow")
            .InvokeAsync()
            .DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task PsCommand_Follow_StopsWatchingConnectionsWhenOutputCloses()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var watcherStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            }
        };

        async IAsyncEnumerable<IReadOnlyList<IAppHostAuxiliaryBackchannel>> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Signalled from finally rather than from a cancellation callback registered here. The command
            // cancels the token and the enumerator can observe that and unwind (disposing such a
            // registration) before the callback has run, so the callback is sometimes never invoked.
            // The finally block runs on every way the enumerator ends, including disposal while suspended.
            // The delay is created before the update is yielded so its cancellation registration is in
            // place before the consumer can react to the update by cancelling and disposing the token source.
            var idle = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            try
            {
                yield return [connection];
                await idle;
            }
            finally
            {
                watcherStopped.TrySetResult();
            }
        }

        var interactionService = new TestInteractionService
        {
            DisplayRawTextCallback = _ => throw new IOException("The pipe is being closed.")
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
            options.AuxiliaryBackchannelMonitorFactory = _ => new TestAuxiliaryBackchannelMonitor { WatchConnectionsHandler = WatchAsync };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("ps --format json --follow")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await watcherStopped.Task.DefaultTimeout();
    }

    private static async IAsyncEnumerable<IReadOnlyList<IAppHostAuxiliaryBackchannel>> IdleConnectionsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PsCommand_Follow_ExitsWhenLauncherIsKilledWhileStreamIsIdle(bool stampStartTime, bool stampStableStartTime)
    {
        // The launcher-death tests above arm the watchdog against a PID that was already gone, so they
        // only prove the immediate pre-tick probe. This one starts with a live launcher, lets the
        // follower reach its idle wait, and only then kills the launcher: the exit must come from the
        // periodic poll noticing the parent disappeared, which is the real orphaned-launcher condition.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            // No AppHost is ever discovered, so the follower idles without writing anything.
            WatchConnectionsHandler = cancellationToken => IdleConnectionsAsync(cancellationToken)
        };

        var timeProvider = new FakeTimeProvider();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.TimeProvider = timeProvider;
        });
        using var launcher = new TestLauncher();
        // A correctly stamped identity must keep the follower alive while the launcher lives.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(
            launcher.Id,
            startTimeUnixSeconds: stampStartTime ? launcher.StartTimeUnixSeconds : null,
            stableStartTimeMilliseconds: stampStableStartTime ? launcher.StableStartTimeMilliseconds : null));
        using var provider = services.BuildServiceProvider();

        var invocation = provider.GetRequiredService<RootCommand>()
            .Parse("ps --format json --follow")
            .InvokeAsync();

        // Run several polls against the live launcher while the follower settles into its idle wait.
        for (var poll = 0; poll < 20; poll++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        Assert.False(invocation.IsCompleted, "ps --follow should still be streaming while its launcher is alive.");

        launcher.Kill();
        await TestLauncher.AdvanceUntilCompletedAsync(timeProvider, invocation);

        var exitCode = await invocation.DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task PsCommand_FollowWithoutJsonFormat_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --follow");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public async Task PsCommand_FollowJsonFormat_StreamsStoppedAppHostWhenConnectionIsRemoved()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var cancellationTokenSource = new CancellationTokenSource();
        var outputLines = new List<string>();
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var textWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            outputLines.Add(line);
            if (outputLines.Count == 1)
            {
                monitor.RemoveConnection("socket.hash1");
                monitor.NotifyConnectionsChanged();
            }
            else if (outputLines.Count == 2)
            {
                cancellationTokenSource.Cancel();
            }
        });

        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                CliProcessId = 5678
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json --follow");

        var exitCode = await result.InvokeAsync(cancellationToken: cancellationTokenSource.Token).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(2, outputLines.Count);

        var initialAppHost = JsonSerializer.Deserialize(outputLines[0], PsCommandJsonContext.RelaxedEscaping.AppHostDisplayInfo);
        var stoppedAppHost = JsonSerializer.Deserialize(outputLines[1], PsCommandJsonContext.RelaxedEscaping.AppHostDisplayInfo);
        Assert.NotNull(initialAppHost);
        Assert.NotNull(stoppedAppHost);
        Assert.Equal(AppHostDisplayStatus.Running, initialAppHost.Status);
        Assert.Equal(AppHostDisplayStatus.Stopped, stoppedAppHost.Status);
        Assert.Equal(initialAppHost.AppHostPath, stoppedAppHost.AppHostPath);
        Assert.Equal(initialAppHost.AppHostPid, stoppedAppHost.AppHostPid);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_IncludesLogFilePath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                CliLogFilePath = "/logs/cli_20260516T120000_abcd1234.log"
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        var appHosts = JsonSerializer.Deserialize(jsonOutput, PsCommandJsonContext.RelaxedEscaping.ListAppHostDisplayInfo);
        Assert.NotNull(appHosts);
        Assert.Single(appHosts);
        Assert.Equal("/logs/cli_20260516T120000_abcd1234.log", appHosts[0].LogFilePath);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_IncludesLogFilePath_FromV2Override()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234,
                CliLogFilePath = "/logs/v1_path.log"
            },
            AppHostInfoResponse = new GetAppHostInfoResponse
            {
                Pid = "1234",
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                AspireHostVersion = "10.0.0",
                CliLogFilePath = "/logs/v2_override_path.log"
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        var appHosts = JsonSerializer.Deserialize(jsonOutput, PsCommandJsonContext.RelaxedEscaping.ListAppHostDisplayInfo);
        Assert.NotNull(appHosts);
        Assert.Single(appHosts);
        Assert.Equal("/logs/v2_override_path.log", appHosts[0].LogFilePath);
    }

    [Fact]
    public async Task PsCommand_JsonFormat_OmitsLogFilePath_WhenNull()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var textWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "App1", "App1.AppHost.csproj"),
                ProcessId = 1234
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = textWriter;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("ps --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join(string.Empty, textWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        var firstElement = document.RootElement[0];
        Assert.False(firstElement.TryGetProperty("logFilePath", out _));
    }

    private sealed class TestAppHostBackchannelServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly TestAppHostRpcTarget _target;
        private readonly List<IDisposable> _disposables = [];

        private TestAppHostBackchannelServer(string appHostPath, int processId, string sdkVersion)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _target = new TestAppHostRpcTarget(appHostPath, processId, sdkVersion);
        }

        public static TestAppHostBackchannelServer Start(string appHostPath, int processId, string sdkVersion)
        {
            var server = new TestAppHostBackchannelServer(appHostPath, processId, sdkVersion);
            server._listener.Start();

            return server;
        }

        public async Task<AppHostAuxiliaryBackchannel> ConnectAsync()
        {
            var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var acceptTask = _listener.AcceptSocketAsync();
            await clientSocket.ConnectAsync((IPEndPoint)_listener.LocalEndpoint).DefaultTimeout();
            var serverSocket = await acceptTask.DefaultTimeout();
            var serverStream = new NetworkStream(serverSocket, ownsSocket: true);
            var messageHandler = new HeaderDelimitedMessageHandler(serverStream, serverStream, BackchannelJsonSerializerContext.CreateRpcMessageFormatter());
            var rpc = new JsonRpc(messageHandler, _target);
            rpc.StartListening();
            _disposables.Add(rpc);
            _disposables.Add(messageHandler);
            _disposables.Add(serverStream);

            return await AppHostAuxiliaryBackchannel.CreateFromSocketAsync(new TestAppHostSocket("socket.hash1"), isInScope: true, NullLogger.Instance, new ProfilingTelemetry(new ConfigurationBuilder().Build()), clientSocket, CancellationToken.None).DefaultTimeout();
        }

        public void Dispose()
        {
            foreach (var disposable in _disposables)
            {
                disposable.Dispose();
            }

            _listener.Stop();
        }
    }

    private sealed class TestAppHostRpcTarget(string appHostPath, int processId, string sdkVersion)
    {
        public Task<AppHostInformation> GetAppHostInformationAsync(CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;

            return Task.FromResult(new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = processId
            });
        }

        public Task<GetCapabilitiesResponse> GetCapabilitiesAsync(GetCapabilitiesRequest? request = null, CancellationToken cancellationToken = default)
        {
            _ = request;
            _ = cancellationToken;
            string[] capabilities = string.IsNullOrEmpty(sdkVersion)
                ? [AuxiliaryBackchannelCapabilities.V1]
                : [AuxiliaryBackchannelCapabilities.V1, AuxiliaryBackchannelCapabilities.V2];

            return Task.FromResult(new GetCapabilitiesResponse
            {
                Capabilities = capabilities
            });
        }

        public Task<GetAppHostInfoResponse> GetAppHostInfoAsync(GetAppHostInfoRequest? request = null, CancellationToken cancellationToken = default)
        {
            _ = request;
            _ = cancellationToken;

            return Task.FromResult(new GetAppHostInfoResponse
            {
                Pid = processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                AspireHostVersion = sdkVersion,
                AppHostPath = appHostPath
            });
        }

        public Task<DashboardUrlsState> GetDashboardUrlsAsync(CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;

            return Task.FromResult(new DashboardUrlsState
            {
                DashboardHealthy = !string.IsNullOrEmpty(appHostPath)
            });
        }
    }

}
