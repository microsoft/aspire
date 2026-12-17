// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Dashboard;
using Aspire.Hosting.Diagnostics;
using Aspire.Shared;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dashboard;

[Trait("Partition", "3")]
public class DashboardRunStateTests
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
        var configuration = CreateConfiguration("incident-42");
        var appHostPath = Path.Combine(Directory.GetCurrentDirectory(), "example", "apphost.mts");
        configuration[DashboardConfigNames.DashboardAppHostPathName.ConfigKey] = appHostPath;
        configuration[DashboardConfigNames.DashboardGitCommitName.ConfigKey] = "startup-commit";
        configuration[DashboardConfigNames.DashboardGitIsDirtyName.ConfigKey] = "true";
        using var state = new DashboardRunState(configuration);
        var environment = new Dictionary<string, object>();

        state.ConfigureEnvironment(environment);
        configuration[DashboardConfigNames.DashboardGitCommitName.ConfigKey] = "watch-update";
        state.ConfigureEnvironment(environment);

        Assert.Equal("incident-42", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
        Assert.Equal(appHostPath, environment[DashboardConfigNames.DashboardAppHostPathName.EnvVarName]);
        Assert.Equal("startup-commit", environment[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal("true", environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(state.DataDirectory, environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName]);
        Assert.Null(state.RunId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("incident-42")]
    public async Task Environment_ResumesOnlyTheConfirmedRunFromThisAppHost(string? requestedId)
    {
        var configuration = CreateConfiguration(requestedId);
        using var state = new DashboardRunState(configuration);
        var initial = new Dictionary<string, object>();
        state.ConfigureEnvironment(initial);
        Assert.Equal("Run", initial[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName]);
        Assert.Equal(requestedId, initial.GetValueOrDefault(DashboardConfigNames.DashboardRunIdName.EnvVarName));

        var effectiveId = requestedId ?? "generated-id";
        var effectiveDirectory = Path.GetFullPath("effective-dashboard-root");
        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = effectiveId, DataDirectory = effectiveDirectory });
        var restart = new Dictionary<string, object>();
        state.ConfigureEnvironment(restart);
        Assert.Equal("Resume", restart[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName]);
        Assert.Equal(effectiveId, restart[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
        Assert.Equal(effectiveDirectory, restart[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName]);

        using var newAppHost = new DashboardRunState(configuration);
        var newLaunch = new Dictionary<string, object>(restart);
        newAppHost.ConfigureEnvironment(newLaunch);
        Assert.Equal("Run", newLaunch[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName]);
        Assert.Equal(requestedId, newLaunch.GetValueOrDefault(DashboardConfigNames.DashboardRunIdName.EnvVarName));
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
    public async Task DataDirectory_DoesNotOverrideDashboardDefaultAndReportsPublishedRoot()
    {
        var configuration = CreateConfiguration(null);
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = null;
        using var state = new DashboardRunState(configuration);
        var environment = new Dictionary<string, object>();
        state.ConfigureEnvironment(environment);
        Assert.False(environment.ContainsKey(DashboardConfigNames.DashboardDataDirectoryName.EnvVarName));
        var actualRoot = Path.Combine(Directory.GetCurrentDirectory(), "dashboard-configured-root");
        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = "generated-id", DataDirectory = actualRoot });

        await state.WaitForPublicationAsync(CancellationToken.None);

        Assert.Equal(actualRoot, state.DataDirectory);
        Assert.Equal("generated-id", state.RunId);
    }

    [Fact]
    public async Task Publication_ReportsOnlyDashboardConfirmedIdentity()
    {
        var configuration = CreateConfiguration("incident-42");
        using var state = new DashboardRunState(configuration);
        state.ConfigureEnvironment(new Dictionary<string, object>());
        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = "incident-42", DataDirectory = state.DataDirectory });

        await state.WaitForPublicationAsync(CancellationToken.None);

        Assert.Equal("incident-42", state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Fact]
    public async Task Publication_RejectsWrongDashboardIdentity()
    {
        var configuration = CreateConfiguration("incident-42");
        using var state = new DashboardRunState(configuration);
        state.ConfigureEnvironment(new Dictionary<string, object>());
        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = "other-run", DataDirectory = state.DataDirectory });

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));

        Assert.Equal("run_id_not_confirmed", exception.ErrorCode);
        Assert.Null(state.RunId);
    }

    [Fact]
    public async Task Publication_RejectsMalformedStatusWithTypedFailure()
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));
        state.ConfigureEnvironment(new Dictionary<string, object>());
        Assert.Throws<JsonException>(() => state.TryReadPublication(new DashboardLogMessage
        {
            Category = DashboardRunHistory.PublicationLogCategory,
            EventId = DashboardRunHistory.PublicationLogEventId,
            State = new JsonObject { ["runId"] = 42, ["dataDirectory"] = state.DataDirectory }
        }));

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));

        Assert.Equal("dashboard_run_startup_failed", exception.ErrorCode);
        Assert.Null(state.RunId);
    }

    [Theory]
    [InlineData("Aspire.Dashboard.Other", DashboardRunHistory.PublicationLogEventId)]
    [InlineData(DashboardRunHistory.PublicationLogCategory, 0)]
    public void Publication_IgnoresOtherCategoriesAndEvents(string category, int eventId)
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));

        Assert.False(state.TryReadPublication(new DashboardLogMessage
        {
            Category = category,
            EventId = eventId,
            Message = "Dashboard run published: incident-42",
            State = new JsonObject { ["runId"] = "incident-42", ["dataDirectory"] = state.DataDirectory }
        }));

        Assert.Null(state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"runId":"incident-42"}""")]
    [InlineData("""{"runId":"incident-42","dataDirectory":"relative"}""")]
    public async Task Publication_RejectsMissingOrInvalidState(string? json)
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));

        Assert.Throws<InvalidDataException>(() => state.TryReadPublication(new DashboardLogMessage
        {
            Category = DashboardRunHistory.PublicationLogCategory,
            EventId = DashboardRunHistory.PublicationLogEventId,
            State = json is null ? null : JsonNode.Parse(json)!.AsObject()
        }));

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));
        Assert.Equal("dashboard_run_startup_failed", exception.ErrorCode);
        Assert.Null(state.RunId);
    }

    [Fact]
    public async Task ReservationFailure_IsTypedAndReportedWithoutHealthyResource()
    {
        var configuration = CreateConfiguration("incident-42");
        using var state = new DashboardRunState(configuration);
        state.ConfigureEnvironment(new Dictionary<string, object>());
        state.DashboardExited = Task.FromResult<int?>(DashboardExitCodes.RunIdAlreadyExists);
        using var services = new ServiceCollection().AddSingleton(state).BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));
        var response = await DashboardUrlsHelper.GetDashboardUrlsAsync(services, NullLogger.Instance);

        Assert.Equal("run_id_already_exists", exception.ErrorCode);
        Assert.Equal("incident-42", exception.RunId);
        Assert.Equal(state.DataDirectory, exception.DataDirectory);
        Assert.False(response.DashboardHealthy);
        Assert.Null(response.RunId);
        Assert.Equal("run_id_already_exists", response.RunErrorCode);
        Assert.Equal($"Dashboard run ID 'incident-42' already exists or is reserved in Dashboard data directory '{state.DataDirectory}'. Choose another run ID or remove the configured ID to generate a new ID.", response.RunErrorMessage);
        Assert.Equal(state.DataDirectory, response.DataDirectory);
    }

    [Fact]
    public async Task Publication_DashboardExitWithoutStatusFailsPromptly()
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));
        state.ConfigureEnvironment(new Dictionary<string, object>());
        var dashboardExited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.DashboardExited = dashboardExited.Task;
        var publication = state.WaitForPublicationAsync(TestContext.Current.CancellationToken);

        Assert.False(publication.IsCompleted);
        dashboardExited.SetResult(null);

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => publication.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("dashboard_run_startup_failed", exception.ErrorCode);
        Assert.Equal("The Dashboard exited before confirming run publication. Exit code: unknown.", exception.Message);
        Assert.Null(state.RunId);
    }

    [Fact]
    public async Task Publication_ReportsDuplicateExitWhileWaitingForPublication()
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));
        state.ConfigureEnvironment(new Dictionary<string, object>());
        var dashboardExited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.DashboardExited = dashboardExited.Task;
        var publication = state.WaitForPublicationAsync(TestContext.Current.CancellationToken);

        dashboardExited.SetResult(DashboardExitCodes.RunIdAlreadyExists);

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => publication.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("run_id_already_exists", exception.ErrorCode);
        Assert.Equal($"Dashboard run ID 'incident-42' already exists or is reserved in Dashboard data directory '{state.DataDirectory}'. Choose another run ID or remove the configured ID to generate a new ID.", exception.Message);
    }

    [Fact]
    public async Task ReservationFailure_DoesNotReportAnUnconfirmedDefaultRoot()
    {
        var configuration = CreateConfiguration("incident-42");
        configuration[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = null;
        using var state = new DashboardRunState(configuration);
        state.DashboardExited = Task.FromResult<int?>(DashboardExitCodes.RunIdAlreadyExists);
        using var services = new ServiceCollection().AddSingleton(state).BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));
        var response = await DashboardUrlsHelper.GetDashboardUrlsAsync(services, NullLogger.Instance);

        Assert.Equal("run_id_already_exists", exception.ErrorCode);
        Assert.Null(exception.DataDirectory);
        Assert.False(response.DashboardHealthy);
        Assert.Equal("run_id_already_exists", response.RunErrorCode);
        Assert.Null(response.DataDirectory);
    }

    [Fact]
    public async Task Publication_WakesAllConcurrentWaiters()
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));
        var first = state.WaitForPublicationAsync(TestContext.Current.CancellationToken);
        var second = state.WaitForPublicationAsync(TestContext.Current.CancellationToken);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = "incident-42", DataDirectory = state.DataDirectory });
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("incident-42", state.RunId);
        Assert.Null(state.ErrorCode);
    }

    [Fact]
    public async Task LegacyDashboard_NoPublicationDoesNotFabricateIdentity()
    {
        using var state = new DashboardRunState(CreateConfiguration(null));
        state.ConfigureEnvironment(new Dictionary<string, object>());

        Assert.Null(state.RunId);
        Assert.Null(state.ErrorCode);
        using var services = new ServiceCollection().AddSingleton(state).BuildServiceProvider();
        var response = await DashboardUrlsHelper.GetDashboardUrlsAsync(services, NullLogger.Instance);
        Assert.False(response.DashboardHealthy);
        Assert.Null(response.RunId);
        Assert.Null(response.RunErrorCode);
    }

    [Fact]
    public async Task AppHostInformation_ReportsPublishedIdentityAdditively()
    {
        var configuration = CreateConfiguration(null);
        configuration["AppHost:Path"] = Path.Combine(Directory.GetCurrentDirectory(), "apphost.csproj");
        using var state = new DashboardRunState(configuration);
        state.ConfigureEnvironment(new Dictionary<string, object>());
        await ReportPublicationAsync(state, new DashboardStartupStatus { RunId = "generated-id", DataDirectory = state.DataDirectory });
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddSingleton(state).AddSingleton<ProfilingTelemetry>().BuildServiceProvider();
        var target = new AuxiliaryBackchannelRpcTarget(
            NullLogger<AuxiliaryBackchannelRpcTarget>.Instance,
            configuration,
            services.GetRequiredService<ProfilingTelemetry>(),
            services);

        var legacy = await target.GetAppHostInformationAsync();
        var current = await target.GetAppHostInfoAsync();

        Assert.Equal("generated-id", legacy.RunId);
        Assert.Equal("generated-id", current.RunId);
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

    private static Task ReportPublicationAsync(DashboardRunState state, DashboardStartupStatus status)
    {
        Assert.True(state.TryReadPublication(new DashboardLogMessage
        {
            Category = DashboardRunHistory.PublicationLogCategory,
            EventId = DashboardRunHistory.PublicationLogEventId,
            Message = "Publication values are read from state, not this message.",
            State = new JsonObject { ["runId"] = status.RunId, ["dataDirectory"] = status.DataDirectory }
        }));

        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(DashboardExitCodes.ValidationFailure, "dashboard_configuration_invalid")]
    [InlineData(DashboardExitCodes.AddressInUse, "dashboard_address_in_use")]
    [InlineData(DashboardExitCodes.UnexpectedError, "dashboard_run_startup_failed")]
    [InlineData(0, "dashboard_run_startup_failed")]
    [InlineData(null, "dashboard_run_startup_failed")]
    public async Task Publication_MapsDashboardExitCodes(int? exitCode, string errorCode)
    {
        using var state = new DashboardRunState(CreateConfiguration("incident-42"));
        state.DashboardExited = Task.FromResult(exitCode);

        var exception = await Assert.ThrowsAsync<DashboardRunStartupException>(() => state.WaitForPublicationAsync(CancellationToken.None));

        Assert.Equal(errorCode, exception.ErrorCode);
        Assert.Null(state.RunId);
    }
}
