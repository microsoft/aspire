// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Preserves startup provenance and reserves the Dashboard run that the AppHost's Dashboard opens.
/// </summary>
internal sealed class DashboardRunState : IDisposable
{
    private readonly string _dataDirectory;
    private readonly bool _hasConfiguredDataDirectory;
    private readonly TaskCompletionSource _reservationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _reservationLock = new();
    private FileLock? _reservation;
    private string? _reservedRunDirectory;
    private bool _disposed;
    private DashboardStartupStatus? _status;
    private string? _dashboardDirectory;
    private HashSet<string>? _dashboardCapabilities;

    public DashboardRunState(IConfiguration configuration)
    {
        RequestedRunId = GetRequestedRunId(configuration);
        var configuredDataDirectory = GetOptionalValue(configuration, DashboardConfigNames.DashboardDataDirectoryName);
        _hasConfiguredDataDirectory = configuredDataDirectory is not null;
        _dataDirectory = DashboardRunHistory.GetDataRoot(configuredDataDirectory is null
            ? null
            : ResolveConfiguredDataDirectory(configuredDataDirectory, configuration["AppHost:Directory"]));
        PersistenceMode = GetPersistenceMode(configuration);
        Metadata = DashboardConfigNames.GetRunMetadata(configuration);

        // The CLI knows the entry point for polyglot hosts. Otherwise use the entry-point metadata,
        // not AppHost:Path (the historical directory identity) or the process working directory.
        var appHostPath = Metadata.GetValueOrDefault(DashboardRunHistory.AppHostPathMetadataKey);
        if (string.IsNullOrWhiteSpace(appHostPath))
        {
            appHostPath = configuration["AppHost:FilePath"];
        }
        if (!string.IsNullOrWhiteSpace(appHostPath))
        {
            var directory = configuration["AppHost:Directory"];
            var fullPath = Path.IsPathFullyQualified(appHostPath)
                ? Path.GetFullPath(appHostPath)
                : Path.GetFullPath(appHostPath, directory ?? throw new InvalidOperationException("AppHost directory is unavailable."));
            Metadata[DashboardRunHistory.AppHostPathMetadataKey] = PathNormalizer.ResolveToFilesystemPath(fullPath);
        }
        else
        {
            Metadata.Remove(DashboardRunHistory.AppHostPathMetadataKey);
        }
    }

    public string? RequestedRunId { get; }
    public string DataDirectory => _dataDirectory;
    public string PersistenceMode { get; }
    public Dictionary<string, string> Metadata { get; }
    public string? RunId => Volatile.Read(ref _status)?.RunId;
    public string? ErrorCode => Volatile.Read(ref _status)?.ErrorCode;
    public string? ErrorMessage => Volatile.Read(ref _status)?.ErrorMessage;

    internal static string ResolveConfiguredDataDirectory(string dataDirectory, string? appHostDirectory) =>
        appHostDirectory is { Length: > 0 } && !Path.IsPathFullyQualified(dataDirectory)
            ? Path.GetFullPath(dataDirectory, appHostDirectory)
            : dataDirectory;

    internal static string? GetOptionalValue(IConfiguration configuration, ConfigName name)
    {
        var value = configuration[name.EnvVarName];
        if (string.IsNullOrWhiteSpace(value))
        {
            value = configuration[name.ConfigKey];
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    internal static string? GetRequestedRunId(IConfiguration configuration) =>
        GetOptionalValue(configuration, DashboardConfigNames.DashboardRunIdName);

    internal static void ValidateConfiguration(IConfiguration configuration, bool isRunMode, bool dashboardEnabled)
    {
        var runId = GetRequestedRunId(configuration);
        if (runId is null)
        {
            return;
        }

        DashboardRunHistory.ValidateRunId(runId);
        var persistenceMode = GetPersistenceMode(configuration);
        if (!isRunMode || !dashboardEnabled || !string.Equals(persistenceMode, "Run", StringComparison.OrdinalIgnoreCase))
        {
            throw new DistributedApplicationException("An explicit Dashboard run ID requires an enabled Dashboard with Run persistence in run mode.");
        }
    }

    private static string GetPersistenceMode(IConfiguration configuration)
    {
        var mode = GetOptionalValue(configuration, DashboardConfigNames.DashboardPersistenceModeName);
        if (mode is null)
        {
            mode = configuration["Aspire:Dashboard:PersistenceMode"];
        }

        // Trim to match the Dashboard, which trims the configured mode before parsing it.
        return string.IsNullOrWhiteSpace(mode) ? "Run" : mode.Trim();
    }

    internal void ConfigureEnvironment(IDictionary<string, object> environment)
    {
        if (RunId is { } runId)
        {
            // Hosting reserved the run under its resolved data root and holds the run lock, so the Dashboard
            // must use that root and open the reserved run. A restarted Dashboard reopens the same run.
            // The AppHost's Dashboard always runs as a local executable that shares the AppHost's filesystem.
            // Running the aspire-dashboard resource as a container isn't supported, so no path mapping is needed.
            environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = _dataDirectory;
            environment[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = "Run";
            environment[DashboardConfigNames.DashboardRunIdName.EnvVarName] = runId;
            environment[DashboardConfigNames.DashboardRunReservedByHostName.EnvVarName] = "true";
        }
        else
        {
            // Without a reserved run (None or Resume persistence), the Dashboard manages its own data.
            // Do not inject a default root over a Dashboard configuration file; explicit AppHost roots are made absolute.
            if (_hasConfiguredDataDirectory)
            {
                environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = _dataDirectory;
            }
            environment[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = PersistenceMode;
            environment.Remove(DashboardConfigNames.DashboardRunIdName.EnvVarName);
            environment.Remove(DashboardConfigNames.DashboardRunReservedByHostName.EnvVarName);
        }

        foreach (var (key, value) in Metadata)
        {
            environment[DashboardConfigNames.GetRunMetadataEnvironmentVariable(key)] = value;
        }
    }

    /// <summary>
    /// Records the capabilities of the Dashboard that Hosting launches from <paramref name="dashboardPath"/>.
    /// </summary>
    /// <remarks>
    /// Only Dashboards launched from a configured path can be inspected. A Dashboard resource supplied by the app model,
    /// such as a project or container, is not checked. A path that doesn't exist isn't checked either, because launching
    /// the Dashboard reports the missing file.
    /// </remarks>
    internal void SetDashboardPath(string dashboardPath)
    {
        if (!File.Exists(dashboardPath))
        {
            return;
        }

        var dashboardDirectory = DashboardCapabilities.GetDashboardDirectory(dashboardPath);
        _dashboardCapabilities = DashboardCapabilities.Read(dashboardDirectory);
        _dashboardDirectory = dashboardDirectory;
    }

    /// <summary>
    /// Reserves the Dashboard run before any resource starts. The requested run ID is used when one is configured;
    /// otherwise a new ID is generated. Nothing is reserved unless the Dashboard uses Run persistence.
    /// </summary>
    /// <remarks>
    /// Reserving up front means the run ID is known before the Dashboard starts, and a duplicate requested ID fails
    /// startup without starting application resources. The run lock is held until this state is disposed when the
    /// AppHost shuts down. The Dashboard is told that its host reserved the run, so it opens the reserved directory
    /// without taking the lock. Other Dashboards see the held lock and neither reuse nor prune the run.
    /// </remarks>
    internal void ReserveRun()
    {
        try
        {
            if (!string.Equals(PersistenceMode, "Run", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_dashboardCapabilities is { } capabilities && !capabilities.Contains(DashboardCapabilities.HostReservedRun))
            {
                // An older Dashboard ignores the reserved run and creates its own, so the run ID reported for this
                // launch would have no telemetry. Fail before any resource starts instead.
                throw Fail(
                    "dashboard_run_unsupported",
                    $"The Aspire Dashboard in '{_dashboardDirectory}' is older than this AppHost's Aspire.Hosting package and can't open the run reserved for it. " +
                    "Update the Aspire CLI and the Aspire.Hosting.AppHost package to the same version as Aspire.Hosting, " +
                    $"or set {DashboardConfigNames.DashboardPersistenceModeName.EnvVarName} to None.");
            }

            FileLock reservation;
            string runId;
            try
            {
                if (RequestedRunId is { } requestedRunId)
                {
                    runId = requestedRunId;
                    reservation = DashboardRunHistory.ReserveRun(_dataDirectory, runId);
                }
                else
                {
                    var startedAt = TimeProvider.System.GetUtcNow();
                    reservation = DashboardRunHistory.ReserveNewRun(_dataDirectory, ref startedAt, out runId);
                }
            }
            catch (DashboardRunIdAlreadyExistsException ex)
            {
                throw Fail("run_id_already_exists", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw Fail("dashboard_run_startup_failed", $"A Dashboard run could not be reserved in Dashboard data directory '{_dataDirectory}': {ex.Message}");
            }

            lock (_reservationLock)
            {
                if (_disposed)
                {
                    reservation.Dispose();
                    throw new ObjectDisposedException(nameof(DashboardRunState));
                }

                _reservation = reservation;
                _reservedRunDirectory = Path.Combine(DashboardRunHistory.GetRunsDirectory(_dataDirectory), runId);
            }

            Interlocked.CompareExchange(ref _status, new DashboardStartupStatus { RunId = runId }, null);
        }
        finally
        {
            _reservationCompleted.TrySetResult();
        }
    }

    private DashboardRunStartupException Fail(string errorCode, string message)
    {
        Interlocked.CompareExchange(ref _status, new DashboardStartupStatus { ErrorCode = errorCode, ErrorMessage = message }, null);

        // Report the recorded status so a concurrent backchannel read and this exception agree.
        return new DashboardRunStartupException(ErrorCode ?? errorCode, RequestedRunId, _dataDirectory, ErrorMessage ?? message);
    }

    /// <summary>
    /// Waits until <see cref="ReserveRun"/> has completed, and throws if the reservation failed.
    /// </summary>
    internal async Task WaitForReservationAsync(CancellationToken cancellationToken)
    {
        await _reservationCompleted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (ErrorCode is { } errorCode)
        {
            throw new DashboardRunStartupException(errorCode, RequestedRunId, _dataDirectory, ErrorMessage);
        }
    }

    public void Dispose()
    {
        _reservationCompleted.TrySetCanceled();

        lock (_reservationLock)
        {
            _disposed = true;
            if (_reservation is null)
            {
                return;
            }

            try
            {
                // A run without run.json was never published, for example because the Dashboard failed
                // to start. Remove it while still holding the lock so the run ID can be used again.
                if (_reservedRunDirectory is not null && !File.Exists(Path.Combine(_reservedRunDirectory, "run.json")))
                {
                    Directory.Delete(_reservedRunDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort. A leftover unpublished directory is not listed as a run, but keeps its ID reserved.
            }
            finally
            {
                _reservation.Dispose();
                _reservation = null;
            }
        }
    }
}

/// <summary>
/// A typed Dashboard run reservation failure that terminates AppHost startup.
/// </summary>
internal sealed class DashboardRunStartupException(string errorCode, string? runId, string? dataDirectory, string? message)
    : DistributedApplicationException(message ?? "Dashboard run reservation failed.")
{
    public string ErrorCode { get; } = errorCode;
    public string? RunId { get; } = runId;
    public string? DataDirectory { get; } = dataDirectory;
}

/// <summary>
/// The result of reserving the Dashboard run.
/// </summary>
internal sealed record DashboardStartupStatus
{
    public string? RunId { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}
