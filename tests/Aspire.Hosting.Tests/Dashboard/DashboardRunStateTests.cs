// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Dashboard;
using Aspire.Hosting.Diagnostics;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dashboard;

[Trait("Partition", "3")]
public class DashboardRunStateTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateFailure_Exits23WithoutBackchannel(bool runAsynchronously)
    {
        // Isolate the process exit status. This failure occurs before IHost.StartAsync, so no
        // backchannel exists to deliver RunErrorCode; the CLI must still receive the duplicate exit.
        RemoteExecutor.Invoke(static asynchronousValue =>
        {
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
            builder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
                throw new DashboardRunStartupException("run_id_already_exists", "incident-42", Path.GetFullPath("dashboard-root"), "Duplicate run ID."));
            using var app = builder.Build();

            if (bool.Parse(asynchronousValue))
            {
                app.RunAsync().GetAwaiter().GetResult();
            }
            else
            {
                app.Run();
            }

            return Environment.ExitCode;
        }, runAsynchronously.ToString(), new RemoteInvokeOptions { ExpectedExitCode = Aspire.Cli.CliExitCodes.RunIdAlreadyExists }).Dispose();
    }

    [Theory]
    [InlineData("a")]
    [InlineData("incident-42_before")]
    [InlineData("20261012T041314628Z")]
    [InlineData("NUL")]
    [InlineData("com1")]
    public void RequestedRunId_ValidatesAtHostingBoundary(string runId)
    {
        var configuration = CreateConfiguration(runId);

        DashboardRunState.ValidateConfiguration(configuration, isRunMode: true, dashboardEnabled: true);
    }

    [Theory]
    [InlineData("../run")]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("-run")]
    [InlineData("run_")]
    [InlineData("é")]
    public void RequestedRunId_RejectsInvalidIdentity(string runId)
    {
        Assert.Throws<ArgumentException>(() => DashboardRunState.ValidateConfiguration(CreateConfiguration(runId), isRunMode: true, dashboardEnabled: true));
    }

    [Fact]
    public void RequestedRunId_RejectsOversizedIdentity()
    {
        Assert.Throws<ArgumentException>(() => DashboardRunState.ValidateConfiguration(CreateConfiguration(new string('a', 65)), isRunMode: true, dashboardEnabled: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void OptionalConfiguration_BlankRunIdIsAbsent(string? runId)
    {
        var configuration = CreateConfiguration(runId);
        using var state = new DashboardRunState(configuration);

        DashboardRunState.ValidateConfiguration(configuration, isRunMode: false, dashboardEnabled: false);
        Assert.Null(state.RequestedRunId);
        Assert.Null(state.RunId);
    }

    [Fact]
    public void RequestedRunId_AcceptsRunPersistenceWithSurroundingWhitespace()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        configuration[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = " Run ";

        DashboardRunState.ValidateConfiguration(configuration, isRunMode: true, dashboardEnabled: true);
        using var state = new DashboardRunState(configuration);
        state.ReserveRun();

        Assert.Equal("Run", state.PersistenceMode);
        Assert.Equal("incident-42", state.RunId);
    }

    [Theory]
    [InlineData("None", true, true)]
    [InlineData("Resume", true, true)]
    [InlineData("Run", false, true)]
    [InlineData("Run", true, false)]
    public void RequestedRunId_RequiresRunPersistenceAndDashboard(string mode, bool isRunMode, bool enabled)
    {
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = mode;

        Assert.Throws<DistributedApplicationException>(() => DashboardRunState.ValidateConfiguration(configuration, isRunMode, enabled));
    }

    [Fact]
    public void Build_RejectsNamedRunWhenDashboardIsDisabled()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration[DashboardConfigNames.DashboardRunIdName.EnvVarName] = "incident-42";

        Assert.Throws<DistributedApplicationException>(builder.Build);
    }

    [Fact]
    public void Environment_PreservesInitialProvenanceAndEntrypoint()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        var appHostPath = Path.Combine(Directory.GetCurrentDirectory(), "example", "apphost.mts");
        configuration[DashboardConfigNames.DashboardAppHostPathName.ConfigKey] = appHostPath;
        configuration[DashboardConfigNames.DashboardGitCommitName.ConfigKey] = "startup-commit";
        configuration[DashboardConfigNames.DashboardGitIsDirtyName.ConfigKey] = "true";
        using var state = new DashboardRunState(configuration);
        state.ReserveRun();
        var environment = new Dictionary<string, object>();

        state.ConfigureEnvironment(environment);
        configuration[DashboardConfigNames.DashboardGitCommitName.ConfigKey] = "watch-update";
        state.ConfigureEnvironment(environment);

        Assert.Equal("incident-42", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
        Assert.Equal(appHostPath, environment[DashboardConfigNames.DashboardAppHostPathName.EnvVarName]);
        Assert.Equal("startup-commit", environment[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal("true", environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(dataDirectory, environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("incident-42")]
    public void Environment_ReservedRunAlwaysOpensTheHostReservedRun(string? requestedId)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration(requestedId);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        state.ReserveRun();
        var environment = new Dictionary<string, object>();

        // A restarted Dashboard receives the same configuration and reopens the same run.
        state.ConfigureEnvironment(environment);
        state.ConfigureEnvironment(environment);

        Assert.NotNull(state.RunId);
        Assert.Equal("Run", environment[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName]);
        Assert.Equal(state.RunId, environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
        Assert.Equal("true", environment[DashboardConfigNames.DashboardRunReservedByHostName.EnvVarName]);
        Assert.Equal(dataDirectory, environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName]);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("Resume")]
    public void Environment_OtherPersistenceModesDoNotReserveARun(string mode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        configuration[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = mode;
        using var state = new DashboardRunState(configuration);
        state.ReserveRun();
        var environment = new Dictionary<string, object>
        {
            [DashboardConfigNames.DashboardRunIdName.EnvVarName] = "stale-run",
            [DashboardConfigNames.DashboardRunReservedByHostName.EnvVarName] = "true"
        };

        state.ConfigureEnvironment(environment);

        Assert.Null(state.RunId);
        Assert.False(Directory.Exists(DashboardRunHistory.GetRunsDirectory(dataDirectory)));
        Assert.Equal(mode, environment[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName]);
        Assert.Equal(dataDirectory, environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName]);
        Assert.False(environment.ContainsKey(DashboardConfigNames.DashboardRunIdName.EnvVarName));
        Assert.False(environment.ContainsKey(DashboardConfigNames.DashboardRunReservedByHostName.EnvVarName));
    }

    [Fact]
    public void Environment_PreservesMetadataKeyCaseAndInitialCustomValues()
    {
        var configuration = CreateConfiguration(null);
        var appHostPath = Path.Combine(Directory.GetCurrentDirectory(), "AppHost.cs");
        configuration["Dashboard:Run:Metadata:ApPhOsTpAtH"] = appHostPath;
        configuration["Dashboard:Run:Metadata:CUSTOMkey"] = "MiXeD value";
        using var state = new DashboardRunState(configuration);
        configuration["Dashboard:Run:Metadata:CUSTOMkey"] = "watch-update";
        var environment = new Dictionary<string, object>();

        state.ConfigureEnvironment(environment);

        Assert.Equal(["DASHBOARD__RUN__METADATA__ApPhOsTpAtH", "DASHBOARD__RUN__METADATA__CUSTOMkey"],
            environment.Keys.Where(key => key.StartsWith("DASHBOARD__RUN__METADATA__", StringComparison.Ordinal)));
        Assert.Equal(appHostPath, environment["DASHBOARD__RUN__METADATA__ApPhOsTpAtH"]);
        Assert.Equal("MiXeD value", environment["DASHBOARD__RUN__METADATA__CUSTOMkey"]);
    }

    [Fact]
    public void Metadata_PreservesStringValuesWithoutInterpretingThem()
    {
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardGitCommitName.ConfigKey] = " ";
        configuration[DashboardConfigNames.DashboardGitIsDirtyName.ConfigKey] = "unknown";
        using var state = new DashboardRunState(configuration);

        Assert.Equal(" ", state.Metadata["gitCommit"]);
        Assert.Equal("unknown", state.Metadata["gitIsDirty"]);
    }

    [Fact]
    public void Entrypoint_ResolvesRelativeToAppHostDirectory()
    {
        var configuration = CreateConfiguration(null);
        configuration["AppHost:Directory"] = Path.Combine(Directory.GetCurrentDirectory(), "entrypoint-directory");
        configuration["AppHost:FilePath"] = "apphost.cs";
        configuration["AppHost:Path"] = Path.Combine(Directory.GetCurrentDirectory(), "not-the-entrypoint");
        using var state = new DashboardRunState(configuration);

        Assert.Equal(Path.Combine(configuration["AppHost:Directory"]!, "apphost.cs"), state.Metadata["appHostPath"]);
    }

    [Fact]
    public void PersistenceMode_BlankEnvironmentFallsBackToConfiguration()
    {
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = " ";
        configuration[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = "None";

        Assert.Throws<DistributedApplicationException>(() => DashboardRunState.ValidateConfiguration(configuration, isRunMode: true, dashboardEnabled: true));
    }

    [Fact]
    public void DataDirectory_UnreservedRunDoesNotOverrideDashboardDefault()
    {
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = null;
        configuration[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = "None";
        using var state = new DashboardRunState(configuration);
        var environment = new Dictionary<string, object>();

        state.ConfigureEnvironment(environment);

        Assert.False(environment.ContainsKey(DashboardConfigNames.DashboardDataDirectoryName.EnvVarName));
    }

    [Fact]
    public async Task Reservation_ReportsRequestedIdentity()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        var reservation = state.WaitForReservationAsync(TestContext.Current.CancellationToken);
        Assert.False(reservation.IsCompleted);

        state.ReserveRun();
        await reservation.DefaultTimeout();

        Assert.Equal("incident-42", state.RunId);
        Assert.Equal(dataDirectory, state.DataDirectory);
        Assert.Null(state.ErrorCode);
        Assert.True(Directory.Exists(Path.Combine(dataDirectory, "runs", "incident-42")));
        Assert.Null(FileLock.TryAcquire(DashboardRunHistory.GetRunLockPath(Path.Combine(dataDirectory, "runs", "incident-42"))));
    }

    [Fact]
    public void Reservation_GeneratesUniqueIdsWhenNoneRequested()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var first = new DashboardRunState(configuration);
        using var second = new DashboardRunState(configuration);

        first.ReserveRun();
        second.ReserveRun();

        Assert.Matches(@"^\d{8}T\d{9}Z$", first.RunId);
        Assert.Matches(@"^\d{8}T\d{9}Z$", second.RunId);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Null(FileLock.TryAcquire(DashboardRunHistory.GetRunLockPath(Path.Combine(dataDirectory, "runs", first.RunId!))));
        Assert.Null(FileLock.TryAcquire(DashboardRunHistory.GetRunLockPath(Path.Combine(dataDirectory, "runs", second.RunId!))));
    }

    [Fact]
    public void Reservation_RejectsRunLockedByAnotherOwner()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var runLock = FileLock.Acquire(DashboardRunHistory.GetRunLockPath(Path.Combine(dataDirectory, "runs", "incident-42")));
        using var state = new DashboardRunState(configuration);

        var exception = Assert.Throws<DashboardRunStartupException>(state.ReserveRun);

        Assert.Equal("run_id_already_exists", exception.ErrorCode);
        Assert.Null(state.RunId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{ "capabilities": [] }""")]
    [InlineData("""{ "capabilities": [ "future-feature" ] }""")]
    [InlineData("not json")]
    public void Reservation_FailsWhenDashboardCannotOpenReservedRun(string? capabilitiesJson)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.CreateDirectory("data").FullName;
        var dashboardDirectory = workspace.CreateDirectory("dashboard").FullName;
        if (capabilitiesJson is not null)
        {
            File.WriteAllText(Path.Combine(dashboardDirectory, DashboardCapabilities.FileName), capabilitiesJson);
        }
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        var dashboardPath = Path.Combine(dashboardDirectory, "Aspire.Dashboard.exe");
        File.WriteAllText(dashboardPath, "");
        state.SetDashboardPath(dashboardPath);

        var exception = Assert.Throws<DashboardRunStartupException>(state.ReserveRun);

        Assert.Equal("dashboard_run_unsupported", exception.ErrorCode);
        Assert.Equal("dashboard_run_unsupported", state.ErrorCode);
        Assert.Null(state.RunId);
        Assert.Contains(dashboardDirectory, exception.Message);
        Assert.False(Directory.Exists(Path.Combine(dataDirectory, "runs")));
    }

    [Theory]
    [InlineData("Aspire.Dashboard.exe", "")]
    [InlineData("aspire-managed.exe", "dashboard")]
    public void Reservation_SucceedsWhenDashboardDeclaresHostReservedRun(string executableName, string dashboardSubdirectory)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.CreateDirectory("data").FullName;
        var bundleDirectory = workspace.CreateDirectory("bundle").FullName;
        var dashboardDirectory = Directory.CreateDirectory(Path.Combine(bundleDirectory, dashboardSubdirectory)).FullName;
        var executableDirectory = Directory.CreateDirectory(Path.Combine(bundleDirectory, dashboardSubdirectory.Length > 0 ? "managed" : "")).FullName;
        File.WriteAllText(Path.Combine(dashboardDirectory, DashboardCapabilities.FileName), $$"""{ "capabilities": [ "future-feature", "{{DashboardCapabilities.HostReservedRun}}" ] }""");
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        var dashboardPath = Path.Combine(executableDirectory, executableName);
        File.WriteAllText(dashboardPath, "");
        state.SetDashboardPath(dashboardPath);

        state.ReserveRun();

        Assert.Equal("incident-42", state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Fact]
    public void Reservation_SucceedsWhenDashboardPathIsSymlinkToDashboardDeclaringHostReservedRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Unix-only: unprivileged symlink creation is not reliable on Windows.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.CreateDirectory("data").FullName;
        var dashboardDirectory = workspace.CreateDirectory("dashboard").FullName;
        var linkDirectory = workspace.CreateDirectory("link").FullName;
        File.WriteAllText(Path.Combine(dashboardDirectory, DashboardCapabilities.FileName), $$"""{ "capabilities": [ "{{DashboardCapabilities.HostReservedRun}}" ] }""");
        var dashboardPath = Path.Combine(dashboardDirectory, "Aspire.Dashboard.exe");
        File.WriteAllText(dashboardPath, "");
        var linkPath = Path.Combine(linkDirectory, "Aspire.Dashboard.exe");
        File.CreateSymbolicLink(linkPath, dashboardPath);
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        state.SetDashboardPath(linkPath);

        state.ReserveRun();

        Assert.Equal("incident-42", state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Fact]
    public void Reservation_MissingDashboardPathIsNotChecked()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.CreateDirectory("data").FullName;
        var dashboardDirectory = workspace.CreateDirectory("dashboard").FullName;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        state.SetDashboardPath(Path.Combine(dashboardDirectory, "missing", "Aspire.Dashboard.exe"));

        state.ReserveRun();

        Assert.Equal("incident-42", state.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_RemovesOnlyAnUnpublishedReservation(bool published)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        var runDirectory = Path.Combine(dataDirectory, "runs", "incident-42");
        var state = new DashboardRunState(configuration);
        state.ReserveRun();
        if (published)
        {
            File.WriteAllText(Path.Combine(runDirectory, "run.json"), "{}");
        }

        state.Dispose();

        Assert.Equal(published, Directory.Exists(runDirectory));
        using var runLock = FileLock.TryAcquire(DashboardRunHistory.GetRunLockPath(runDirectory));
        Assert.NotNull(runLock);
    }

    [Fact]
    public async Task ReservationFailure_IsTypedAndReportedWithoutHealthyResource()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        Directory.CreateDirectory(Path.Combine(dataDirectory, "runs", "INCIDENT-42"));
        using var state = new DashboardRunState(configuration);
        var model = new DistributedApplicationModel([new ExecutableResource(KnownResourceNames.AspireDashboard, "dashboard", Directory.GetCurrentDirectory())]);
        using var services = new ServiceCollection().AddSingleton(state).AddSingleton(model).BuildServiceProvider();

        Assert.Throws<DashboardRunStartupException>(state.ReserveRun);
        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForReservationAsync(CancellationToken.None));
        var response = await DashboardUrlsHelper.GetDashboardUrlsAsync(services, NullLogger.Instance).DefaultTimeout();

        Assert.Equal("run_id_already_exists", exception.ErrorCode);
        Assert.Equal("incident-42", exception.RunId);
        Assert.Equal(state.DataDirectory, exception.DataDirectory);
        Assert.False(response.DashboardHealthy);
        Assert.Null(response.RunId);
        Assert.Equal("run_id_already_exists", response.RunErrorCode);
        Assert.Equal($"Run ID 'incident-42' already exists or is reserved in Dashboard data directory '{dataDirectory}'. Choose another run ID or omit it to generate a new ID.", response.RunErrorMessage);
        Assert.Equal(state.DataDirectory, response.DataDirectory);
    }

    [Fact]
    public async Task Reservation_WakesAllConcurrentWaiters()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        using var state = new DashboardRunState(configuration);
        var first = state.WaitForReservationAsync(TestContext.Current.CancellationToken);
        var second = state.WaitForReservationAsync(TestContext.Current.CancellationToken);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        state.ReserveRun();
        await Task.WhenAll(first, second).DefaultTimeout();

        Assert.Equal("incident-42", state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Fact]
    public async Task AppHostInformation_ReportsReservedIdentityAdditively()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dataDirectory = workspace.Path;
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = dataDirectory;
        configuration["AppHost:Path"] = Path.Combine(Directory.GetCurrentDirectory(), "apphost.csproj");
        using var state = new DashboardRunState(configuration);
        state.ReserveRun();
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddSingleton(state).AddSingleton<ProfilingTelemetry>().BuildServiceProvider();
        var target = new AuxiliaryBackchannelRpcTarget(
            NullLogger<AuxiliaryBackchannelRpcTarget>.Instance,
            configuration,
            services.GetRequiredService<ProfilingTelemetry>(),
            services);

        var legacy = await target.GetAppHostInformationAsync();
        var current = await target.GetAppHostInfoAsync();

        Assert.NotNull(state.RunId);
        Assert.Equal(state.RunId, legacy.RunId);
        Assert.Equal(state.RunId, current.RunId);
        Assert.Equal(configuration["AppHost:Path"], current.AppHostPath);
    }

    [Fact]
    public void LegacyDashboardResponse_NewFieldsRemainUnavailable()
    {
        var state = JsonSerializer.Deserialize<DashboardUrlsState>("""{"DashboardHealthy":true,"BaseUrlWithLoginToken":"http://localhost"}""");

        Assert.NotNull(state);
        Assert.True(state.DashboardHealthy);
        Assert.Null(state.RunId);
        Assert.Null(state.DataDirectory);
        Assert.Null(state.RunErrorCode);
        Assert.Null(state.RunErrorMessage);
    }

    private static ConfigurationManager CreateConfiguration(string? runId)
    {
        var configuration = new ConfigurationManager();
        configuration[DashboardConfigNames.DashboardRunIdName.EnvVarName] = runId;
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = Path.Combine(Directory.GetCurrentDirectory(), "unused-dashboard-root");

        return configuration;
    }
}
