// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Backchannel;

public class AppHostConnectionResolverTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitChildProject_ChecksAncestorSource()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        await TestConfigSourceServices.SaveBindingAsync(new ConfigSource
        {
            Repository = "https://git.example/configuration",
            Path = "aspire.config.json",
            AppliedVersion = "version-1"
        }, workspace.WorkspaceRoot, CancellationToken.None);
        var configPath = Path.Combine(workspace.Path, AspireConfigFile.FileName);
        var originalConfiguration = await File.ReadAllTextAsync(configPath);
        var git = new TestConfigSourceRepository { InspectConfiguration = (_, _) => Task.FromResult("version-2") };
        var interaction = new TestInteractionService();
        using var sources = TestConfigSourceServices.Create(executionContext, git: git, interaction: interaction);
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            interaction,
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources);

        var result = await resolver.ResolveConnectionAsync(
            projectFile, "Scanning", "Select", SharedCommandStrings.AppHostNotRunning, TestContext.Current.CancellationToken);
        await sources.WaitForChecksAsync();
        sources.NotifyIfUpdateAvailable();

        Assert.False(result.Success);
        Assert.Equal(1, git.CheckCalls);
        Assert.Equal(0, git.Calls);
        Assert.Equal(ConfigSourceStrings.UpdateAvailable, Assert.Single(interaction.DisplayedMessages).Message);
        Assert.Equal(originalConfiguration, await File.ReadAllTextAsync(configPath));
        Assert.False(File.Exists(Path.Combine(projectFile.Directory!.FullName, AspireConfigFile.FileName)));
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFile_PreservesFastPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        var interactionService = new TestInteractionService();
        var projectLocatorInvoked = false;
        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
            {
                projectLocatorInvoked = true;
                throw new ProjectLocatorException("should not be invoked", ProjectLocatorFailureReason.ProjectFileDoesntExist);
            }
        };
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            interactionService,
            projectLocator,
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(projectLocatorInvoked);
        Assert.False(result.Success);
        Assert.False(result.IsProjectResolutionError);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.AppHostNotRunningAtPath, Path.Combine("TestAppHost", "TestAppHost.csproj"), "aspire run"),
            result.ErrorMessage);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFile_DeletesDeadPidSocketAndReturnsNotRunning()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        // Key the socket exactly as a running AppHost does. On macOS the temp workspace lives
        // under /var -> /private/var, so the unresolved and canonical paths differ.
        var socketPath = CreateMatchingSocketFile(projectFile.FullName, workspace.WorkspaceRoot, int.MaxValue - 1);
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.AppHostNotRunningAtPath, Path.Combine("TestAppHost", "TestAppHost.csproj"), "aspire run"),
            result.ErrorMessage);
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFileAndPid_SelectsMatchingInstance()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        using var otherServer = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 1111);
        using var requestedServer = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 2222);
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService { SupportsSelectionPrompts = false },
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources,
            (_, _, _, _) => [otherServer.AppHostSocket, requestedServer.AppHostSocket]);

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken,
            appHostPid: 2222);

        Assert.True(result.Success);
        using var connection = result.Connection;
        Assert.Equal(2222, connection.AppHostInfo?.ProcessId);
        await otherServer.WaitForClientDisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var appHostInfo = await connection.GetAppHostInfoV2Async(TestContext.Current.CancellationToken);
        Assert.Equal("2222", appHostInfo?.Pid);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFile_DisposingResultClosesConnection()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        using var server = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 1111);
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources,
            (_, _, _, _) => [server.AppHostSocket]);

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.OwnsConnection);
        Assert.False(server.WaitForClientDisconnectAsync().IsCompleted);

        result.Dispose();

        await server.WaitForClientDisconnectAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFile_DisposeAsyncWaitsForAppHostToClose()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        using var server = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 1113);
        server.CloseOnClientDisconnect = false;
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = CreateResolver(executionContext, sources, server);

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        var connection = Assert.IsType<AppHostAuxiliaryBackchannel>(result.Connection);
        connection.GracefulCloseTimeout = Timeout.InfiniteTimeSpan;

        var disposeTask = result.DisposeAsync().AsTask();

        // The AppHost reads a clean end of stream while the CLI still holds its socket, and the CLI
        // releases the socket only after the AppHost closes its side, so the AppHost never sees a reset.
        await server.WaitForClientDisconnectAsync().DefaultTimeout();
        Assert.False(disposeTask.IsCompleted);

        server.CloseConnection();

        await disposeTask.DefaultTimeout();
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitProjectFile_DisposeAsyncIsBoundedWhenAppHostDoesNotClose()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        using var server = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 1114);
        server.CloseOnClientDisconnect = false;
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = CreateResolver(executionContext, sources, server);

        var result = await resolver.ResolveConnectionAsync(
            projectFile,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        var connection = Assert.IsType<AppHostAuxiliaryBackchannel>(result.Connection);
        connection.GracefulCloseTimeout = TimeSpan.FromMilliseconds(50);
        var rpc = connection.Rpc!;

        await result.DisposeAsync().AsTask().DefaultTimeout();

        await server.WaitForClientDisconnectAsync().DefaultTimeout();
        Assert.True(rpc.IsDisposed);
    }

    [Fact]
    public async Task GetDashboardApiAsync_WithExplicitProjectFile_KeepsConnectionOpenUntilResultDisposed()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var projectFile = CreateProjectFile(workspace.WorkspaceRoot, "TestAppHost", "TestAppHost.csproj");
        using var server = TestResolverBackchannelServer.Start(projectFile.FullName, processId: 1112);
        server.Target.DashboardInfo = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:18888",
            ApiToken = "test-token",
            DashboardUrls = ["http://localhost:18888/login?t=abc"]
        };
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources,
            (_, _, _, _) => [server.AppHostSocket]);

        var dashboardApi = await TelemetryCommandHelpers.GetDashboardApiAsync(
            resolver,
            new TestInteractionService(),
            new TestHttpClientFactory(),
            NullLogger.Instance,
            projectFile,
            dashboardUrl: null,
            apiKey: null,
            requireDashboard: true,
            TestContext.Current.CancellationToken);

        Assert.True(dashboardApi.Success);
        Assert.Equal("http://localhost:18888", dashboardApi.BaseUrl);

        // Commands such as 'aspire export' keep using the connection after the helper returns.
        var dashboardInfo = await dashboardApi.Connection!.GetDashboardInfoV2Async(TestContext.Current.CancellationToken);
        Assert.Equal("test-token", dashboardInfo?.ApiToken);
        Assert.False(server.WaitForClientDisconnectAsync().IsCompleted);

        dashboardApi.Dispose();

        await server.WaitForClientDisconnectAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithMonitorConnection_DisposingResultLeavesConnectionOpen()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var connection = new TestAppHostAuxiliaryBackchannel { IsInScope = true };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", connection);
        using var sources = TestConfigSourceServices.Create(executionContext);
        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources);

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Same(connection, result.Connection);
        Assert.False(result.OwnsConnection);

        result.Dispose();

        // The monitor owns this connection and may hand it to later callers.
        Assert.Equal(0, connection.DisposeCallCount);
    }

    [Fact]
    public void IsProjectResolutionError_WithNonProjectResolutionExitCode_ReturnsFalse()
    {
        var result = new AppHostConnectionResult
        {
            ErrorMessage = "failed",
            ExitCode = CliExitCodes.FailedToCreateNewProject
        };

        Assert.False(result.IsProjectResolutionError);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitDirectoryAndMultipleAppHosts_ReturnsDirectorySpecificError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory("Apps");
        var interactionService = new TestInteractionService();
        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                throw new ProjectLocatorException("multiple", ProjectLocatorFailureReason.MultipleProjectFilesFound)
        };
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            interactionService,
            projectLocator,
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            new FileInfo(appHostDirectory.FullName),
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.IsProjectResolutionError);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.ProjectOptionSpecifiedDirectoryContainsMultipleAppHosts, "--apphost"), result.ErrorMessage);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitDirectoryAndOnlyUnbuildableAppHosts_ReturnsProjectResolutionError()
    {
        // Connection commands (stop, logs, describe, ps) decide between "the AppHost is not running" and
        // "we could not resolve a project" purely from the exit code. A resolution failure that is not
        // classified as one produces success-shaped output for a command that resolved nothing.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory("Apps");
        var interactionService = new TestInteractionService();
        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                throw new ProjectLocatorException(ErrorStrings.AppHostsMayNotBeBuildable, ProjectLocatorFailureReason.AppHostsMayNotBeBuildable)
        };
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            interactionService,
            projectLocator,
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            new FileInfo(appHostDirectory.FullName),
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.IsProjectResolutionError);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
        Assert.Equal(InteractionServiceStrings.UnbuildableAppHostsDetected, result.ErrorMessage);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithExplicitDirectoryAndNoAppHosts_ReturnsDirectorySpecificError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory("Apps");
        var interactionService = new TestInteractionService();
        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                throw new ProjectLocatorException("missing", ProjectLocatorFailureReason.ProjectFileDoesntExist)
        };
        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            interactionService,
            projectLocator,
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            new FileInfo(appHostDirectory.FullName),
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.IsProjectResolutionError);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.ProjectOptionSpecifiedDirectoryContainsNoAppHosts, "--apphost"), result.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveConnectionAsync_WithoutPickerWithOnlyOutOfScopeAppHosts_ReturnsModeSpecificError(bool supportsInteractiveTerminalInput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-other", new TestAppHostAuxiliaryBackchannel { IsInScope = false });

        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            new TestCliHostEnvironment(supportsInteractiveTerminalInput: supportsInteractiveTerminalInput),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.IsProjectResolutionError);
        Assert.Equal(
            supportsInteractiveTerminalInput ? SharedCommandStrings.RunningAppHostSelectionUnavailable : SharedCommandStrings.AppHostNotRunning,
            result.ErrorMessage);
        Assert.Equal(supportsInteractiveTerminalInput ? CliExitCodes.MissingRequiredArgument : CliExitCodes.FailedToFindProject, result.ExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveConnectionAsync_WhenPickerUnavailableWithMultipleInScopeAppHosts_ReturnsActionableError(bool supportsInteractiveTerminalInput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-one", new TestAppHostAuxiliaryBackchannel { IsInScope = true });
        monitor.AddConnection("socket-two", new TestAppHostAuxiliaryBackchannel { IsInScope = true });

        // An interactive session with a redirected std handle can't show the picker, but the user
        // didn't opt into non-interactive mode, so the error shouldn't claim that they did.
        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            new TestCliHostEnvironment(supportsInteractiveInput: false, supportsInteractiveTerminalInput: supportsInteractiveTerminalInput),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.IsProjectResolutionError);
        Assert.Equal(
            supportsInteractiveTerminalInput ? SharedCommandStrings.RunningAppHostSelectionUnavailable : SharedCommandStrings.MultipleAppHostsNonInteractive,
            result.ErrorMessage);
        Assert.Equal(CliExitCodes.MissingRequiredArgument, result.ExitCode);
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithSymlinkedProjectPath_ResolvesToCanonicalSocketKey()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/17618.
        // A running AppHost keys its backchannel socket off the filesystem-canonical path
        // (its process working directory is already physical, e.g. /tmp -> /private/tmp
        // on macOS). The explicit --apphost lookup must resolve symlinks the same way or
        // it computes a different appHostId and reports "no running AppHost" even though
        // one is running. We assert the orphaned socket keyed off the canonical path is
        // found (and pruned) when the resolver is handed a symlinked project path.
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Symlink resolution test only runs on Linux/macOS where unprivileged symlink creation is reliable.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);

        // Real project file under a "real" directory.
        var realDirectory = workspace.WorkspaceRoot.CreateSubdirectory("real");
        var realProjectFile = new FileInfo(Path.Combine(realDirectory.FullName, "TestAppHost.csproj"));
        File.WriteAllText(realProjectFile.FullName, "<Project />");

        // Symlink "link" -> "real"; the project is addressed through the symlink.
        var symlinkDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "link");
        Directory.CreateSymbolicLink(symlinkDirectory, realDirectory.FullName);
        var projectFileViaSymlink = new FileInfo(Path.Combine(symlinkDirectory, "TestAppHost.csproj"));

        // Create the orphaned socket using the producer's canonical path with a dead PID.
        var socketPath = CreateMatchingSocketFile(projectFileViaSymlink.FullName, workspace.WorkspaceRoot, int.MaxValue - 1);

        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFileViaSymlink,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        // The socket was located via the filesystem-canonical key and pruned because its PID is dead.
        // Before the fix the resolver hashed the unresolved symlink path, never matched this
        // socket, and left it on disk.
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task ResolveConnectionAsync_WithPreviousMacOSCasingKey_FindsSocket()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(),
            "This compatibility scenario is specific to case-insensitive macOS filesystems.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory("AppHost");
        var projectFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "TestAppHost.csproj"));
        File.WriteAllText(projectFile.FullName, "<Project />");

        var differentlyCasedProjectPath = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            "apphost",
            "testapphost.csproj");
        Assert.SkipWhen(!File.Exists(differentlyCasedProjectPath),
            "This test requires a case-insensitive filesystem.");

        // Previous AppHosts resolved symlinks but preserved caller-supplied casing. The current
        // resolver must search that compact key as a fallback after computing the canonical key.
        var previousSocketKeyPath = PathNormalizer.ResolveSymlinks(differentlyCasedProjectPath);
        Assert.NotEqual(PathNormalizer.ResolveToFilesystemPath(differentlyCasedProjectPath), previousSocketKeyPath);
        var socketPath = CreateSocketFileForKey(
            previousSocketKeyPath,
            workspace.WorkspaceRoot,
            int.MaxValue - 1);

        var resolver = new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            new FileInfo(differentlyCasedProjectPath),
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task ResolveConnectionAsync_RestrictedToWorktreeWithAppHostOutsideWorkingDirectory_PromptsForSelection()
    {
        // `aspire stop` restricts selection to the current worktree, but an AppHost that merely
        // lives outside the working directory (running `aspire stop` from repo/tests while the
        // AppHost is at repo/AppHost) is still in that worktree and must stay selectable.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".git"));
        var workingDirectory = workspace.WorkspaceRoot.CreateSubdirectory("tests");
        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: workspace.WorkspaceRoot);

        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost", "AppHost.csproj");
        var connection = CreateOutOfScopeConnection(appHostPath);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-sibling", connection);
        var interactionService = new TestInteractionService();

        var resolver = new AppHostConnectionResolver(
            monitor,
            interactionService,
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken,
            restrictToCurrentWorktree: true);

        Assert.True(result.Success);
        Assert.Same(connection, result.Connection);
        Assert.Equal(SharedCommandStrings.NoInScopeAppHostsShowingAll, Assert.Single(interactionService.DisplayedMessages).Message);
    }

    [Fact]
    public async Task ResolveConnectionAsync_RestrictedToWorktreeWithAppHostInDifferentWorktree_ReturnsWorktreeSpecificError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostPath = CreateLinkedWorktreeAppHostPath(workspace.WorkspaceRoot);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-worktree", CreateOutOfScopeConnection(appHostPath));
        var interactionService = new TestInteractionService
        {
            PromptForSelectionCallback = (_, _, _, _) =>
                throw new InvalidOperationException("AppHosts in another worktree must not be offered when selection is restricted.")
        };

        var resolver = new AppHostConnectionResolver(
            monitor,
            interactionService,
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken,
            restrictToCurrentWorktree: true);

        Assert.False(result.Success);
        // "Use 'aspire run' to start one first" would be wrong: an AppHost is running, just not here.
        Assert.Equal(SharedCommandStrings.AppHostNotRunningInCurrentWorktree, result.ErrorMessage);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
    }

    [Fact]
    public async Task ResolveConnectionAsync_UnrestrictedWithAppHostInDifferentWorktree_PromptsForSelection()
    {
        // Only `aspire stop` opts into the worktree restriction; every other connection command
        // keeps offering whatever is running.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostPath = CreateLinkedWorktreeAppHostPath(workspace.WorkspaceRoot);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);

        var connection = CreateOutOfScopeConnection(appHostPath);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-worktree", connection);

        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Same(connection, result.Connection);
    }

    [Fact]
    public async Task ResolveConnectionAsync_NonInteractiveRestrictedToWorktree_ReturnsNotFoundError()
    {
        // A host that cannot prompt gets the same not-found answer it always did, even when the
        // AppHost would have been selectable interactively.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".git"));
        var workingDirectory = workspace.WorkspaceRoot.CreateSubdirectory("tests");
        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: workspace.WorkspaceRoot);

        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost", "AppHost.csproj");
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-sibling", CreateOutOfScopeConnection(appHostPath));

        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateNonInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken,
            restrictToCurrentWorktree: true);

        Assert.False(result.Success);
        Assert.Equal(SharedCommandStrings.AppHostNotRunning, result.ErrorMessage);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
    }

    [Fact]
    public async Task ResolveConnectionAsync_NonInteractiveFromSiblingDirectory_SelectsAppHostConfiguredInAspireConfig()
    {
        // `aspire start` from repo/sibling starts the AppHost configured in repo/aspire.config.json,
        // so `aspire wait`/`describe`/`logs` from the same directory must resolve that AppHost too.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".git"));
        var workingDirectory = workspace.WorkspaceRoot.CreateSubdirectory("sibling");
        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: workspace.WorkspaceRoot);

        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory(Path.Combine("src", "MyApp.AppHost"));
        var appHostPath = Path.Combine(appHostDirectory.FullName, "MyApp.AppHost.csproj");
        File.WriteAllText(appHostPath, "<Project />");
        var connection = CreateOutOfScopeConnection(appHostPath);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-configured", connection);
        var projectLocator = new TestProjectLocator
        {
            GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(new FileInfo(appHostPath))
        };

        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            projectLocator,
            executionContext,
            TestHelpers.CreateNonInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Same(connection, result.Connection);
    }

    [Fact]
    public async Task ResolveConnectionAsync_NonInteractiveFromSiblingDirectory_DoesNotSelectAppHostOtherThanConfiguredOne()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".git"));
        var workingDirectory = workspace.WorkspaceRoot.CreateSubdirectory("sibling");
        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: workspace.WorkspaceRoot);

        var configuredAppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "src", "MyApp.AppHost", "MyApp.AppHost.csproj");
        var otherAppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "src", "Other.AppHost", "Other.AppHost.csproj");
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket-other", CreateOutOfScopeConnection(otherAppHostPath));
        var projectLocator = new TestProjectLocator
        {
            GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(new FileInfo(configuredAppHostPath))
        };

        var resolver = new AppHostConnectionResolver(
            monitor,
            new TestInteractionService(),
            projectLocator,
            executionContext,
            TestHelpers.CreateNonInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            TestConfigSourceServices.Create(executionContext));

        var result = await resolver.ResolveConnectionAsync(
            projectFile: null,
            "Scanning",
            "Select",
            SharedCommandStrings.AppHostNotRunning,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(SharedCommandStrings.AppHostNotRunning, result.ErrorMessage);
        Assert.Equal(CliExitCodes.FailedToFindProject, result.ExitCode);
    }

    private static AppHostConnectionResolver CreateResolver(CliExecutionContext executionContext, ConfigSourceService sources, TestResolverBackchannelServer server)
    {
        return new AppHostConnectionResolver(
            new TestAuxiliaryBackchannelMonitor(),
            new TestInteractionService(),
            new TestProjectLocator(),
            executionContext,
            TestHelpers.CreateInteractiveHostEnvironment(),
            NullLogger<AppHostConnectionResolver>.Instance,
            new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            sources,
            (_, _, _, _) => [server.AppHostSocket]);
    }

    private static CliExecutionContext CreateExecutionContext(DirectoryInfo workingDirectory)
    {
        return TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: workingDirectory);
    }

    private static TestAppHostAuxiliaryBackchannel CreateOutOfScopeConnection(string appHostPath)
    {
        return new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = false,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = Environment.ProcessId
            }
        };
    }

    /// <summary>
    /// Creates a linked worktree nested under <paramref name="primaryCheckout"/> and returns an
    /// AppHost path inside it. The primary checkout gets a real <c>.git</c> directory so the
    /// ancestor walk stops there instead of escaping into whatever repo owns the temp directory.
    /// </summary>
    private static string CreateLinkedWorktreeAppHostPath(DirectoryInfo primaryCheckout)
    {
        var commonGitDirectory = Path.Combine(primaryCheckout.FullName, ".git");
        Directory.CreateDirectory(commonGitDirectory);
        var worktreeRoot = Directory.CreateDirectory(Path.Combine(primaryCheckout.FullName, ".worktrees", "feature")).FullName;
        TestGitWorktree.WriteLinkedWorktreeMetadata(worktreeRoot, commonGitDirectory);
        return Path.Combine(worktreeRoot, "AppHost", "AppHost.csproj");
    }

    private static FileInfo CreateProjectFile(DirectoryInfo workingDirectory, string directoryName, string fileName)
    {
        var directory = workingDirectory.CreateSubdirectory(directoryName);
        var projectFile = new FileInfo(Path.Combine(directory.FullName, fileName));
        File.WriteAllText(projectFile.FullName, "<Project />");
        return projectFile;
    }

    private static string CreateMatchingSocketFile(string appHostPath, DirectoryInfo homeDirectory, int pid)
    {
        return CreateSocketFileForKey(
            PathNormalizer.ResolveToFilesystemPath(appHostPath),
            homeDirectory,
            pid);
    }

    private static string CreateSocketFileForKey(string socketKeyPath, DirectoryInfo homeDirectory, int pid)
    {
        var backchannelsDir = Path.Combine(homeDirectory.FullName, ".aspire", "cli", "bch");
        Directory.CreateDirectory(backchannelsDir);

        var prefix = BackchannelConstants.ComputeSocketPrefix(socketKeyPath, homeDirectory.FullName);
        var appHostId = Path.GetFileName(prefix);
        var socketPath = Path.Combine(
            backchannelsDir,
            $"{appHostId}a1b2C3d4.{pid.ToString(CultureInfo.InvariantCulture)}");
        File.WriteAllText(socketPath, "");
        return socketPath;
    }
}
