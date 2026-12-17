// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Preserves startup provenance and the Dashboard's authoritative publication result.
/// </summary>
internal sealed class DashboardRunState : IDisposable
{
    private readonly string _dataDirectory;
    private readonly bool _hasConfiguredDataDirectory;
    private readonly TaskCompletionSource _publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DashboardStartupStatus? _status;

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
    public string DataDirectory => Volatile.Read(ref _status)?.DataDirectory ?? _dataDirectory;
    internal string? ReportedDataDirectory => Volatile.Read(ref _status)?.DataDirectory;
    public string PersistenceMode { get; }
    public Dictionary<string, string> Metadata { get; }
    public string? RunId => Volatile.Read(ref _status)?.RunId;
    public string? ErrorCode => Volatile.Read(ref _status)?.ErrorCode;
    public string? ErrorMessage => Volatile.Read(ref _status)?.ErrorMessage;
    // Share the startup gate's exit watch with concurrent backchannel publication waits.
    internal Task<int?>? DashboardExited { get; set; }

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

        return string.IsNullOrWhiteSpace(mode) ? "Run" : mode;
    }

    internal void ConfigureEnvironment(IDictionary<string, object> environment)
    {
        var isRunPersistence = string.Equals(PersistenceMode, "Run", StringComparison.OrdinalIgnoreCase);
        var status = Volatile.Read(ref _status);
        var runId = RequestedRunId;
        var persistenceMode = PersistenceMode;

        // Do not inject a default root over a Dashboard configuration file. The published status
        // reports the root actually used by the Dashboard; explicit AppHost roots are made absolute.
        if (isRunPersistence && status is { RunId: { } confirmedRunId, DataDirectory: { } confirmedDirectory })
        {
            environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = confirmedDirectory;
            runId = confirmedRunId;
            persistenceMode = "Resume";
        }
        else if (_hasConfiguredDataDirectory)
        {
            environment[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = _dataDirectory;
        }
        // DCP clears the cached environment callbacks on restart. Resume with an explicit ID
        // reopens that retained run instead of the application-named database used by plain Resume.
        environment[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = persistenceMode;
        SetOptional(environment, DashboardConfigNames.DashboardRunIdName, runId);
        foreach (var (key, value) in Metadata)
        {
            environment[DashboardConfigNames.GetRunMetadataEnvironmentVariable(key)] = value;
        }
    }

    private static void SetOptional(IDictionary<string, object> environment, ConfigName name, string? value)
    {
        environment.Remove(name.EnvVarName);
        if (value is not null)
        {
            environment[name.EnvVarName] = value;
        }
    }

    internal bool TryReadPublication(DashboardLogMessage logMessage)
    {
        if (logMessage.Category != DashboardRunHistory.PublicationLogCategory ||
            logMessage.EventId != DashboardRunHistory.PublicationLogEventId)
        {
            return false;
        }
        // The JSON console formatter emits {"EventId":1,"Category":"Aspire.Dashboard.Data.DashboardRunStore",
        // "State":{"runId":"incident-42","dataDirectory":"C:\\data",...},...}.
        // Read the structured state, not the human-readable Message or its escaped path.
        try
        {
            var publication = logMessage.State?.Deserialize(DashboardRunHistory.CatalogJson.DashboardRunPublication)
                ?? throw new InvalidDataException("Dashboard run publication is empty.");
            if (publication.DataDirectory is null || !Path.IsPathFullyQualified(publication.DataDirectory))
            {
                throw new InvalidDataException("Dashboard run publication does not contain an absolute data directory.");
            }
            if (publication.RunId is null)
            {
                throw new InvalidDataException("Dashboard run publication does not contain a run ID.");
            }
            DashboardRunHistory.ValidateRunId(publication.RunId);
            var status = new DashboardStartupStatus { RunId = publication.RunId, DataDirectory = publication.DataDirectory };
            if (RequestedRunId is not null && !string.Equals(publication.RunId, RequestedRunId, StringComparison.Ordinal))
            {
                status = status with
                {
                    RunId = null,
                    ErrorCode = "run_id_not_confirmed",
                    ErrorMessage = "The Dashboard did not publish the requested run ID."
                };
            }
            SetStatus(status);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or ArgumentException)
        {
            SetStatus(new DashboardStartupStatus
            {
                DataDirectory = _hasConfiguredDataDirectory ? _dataDirectory : null,
                ErrorCode = "dashboard_run_startup_failed",
                ErrorMessage = $"The Dashboard run publication could not be read: {ex.Message}"
            });
            throw;
        }

        return true;
    }

    private void SetStatus(DashboardStartupStatus status)
    {
        Interlocked.CompareExchange(ref _status, status, null);
        _publication.TrySetResult();
    }

    internal async Task WaitForPublicationAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (Volatile.Read(ref _status) is null)
            {
                if (DashboardExited is { IsCompleted: true } dashboardExited)
                {
                    var exitCode = await dashboardExited.ConfigureAwait(false);
                    var (code, message) = exitCode switch
                    {
                        DashboardExitCodes.RunIdAlreadyExists => ("run_id_already_exists",
                            $"Dashboard run ID '{RequestedRunId}' already exists or is reserved" +
                            (_hasConfiguredDataDirectory ? $" in Dashboard data directory '{_dataDirectory}'" : string.Empty) +
                            ". Choose another run ID or remove the configured ID to generate a new ID."),
                        DashboardExitCodes.ValidationFailure => ("dashboard_configuration_invalid", "The Dashboard exited because its configuration is invalid."),
                        DashboardExitCodes.AddressInUse => ("dashboard_address_in_use", "The Dashboard exited because a configured address is already in use."),
                        _ => ("dashboard_run_startup_failed", $"The Dashboard exited before confirming run publication. Exit code: {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.")
                    };
                    SetStatus(new DashboardStartupStatus
                    {
                        DataDirectory = _hasConfiguredDataDirectory ? _dataDirectory : null,
                        ErrorCode = code,
                        ErrorMessage = message
                    });
                }
                else if (DashboardExited is { } exit)
                {
                    await Task.WhenAny(_publication.Task, exit).WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                else
                {
                    await _publication.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            SetStatus(new DashboardStartupStatus
            {
                DataDirectory = _hasConfiguredDataDirectory ? _dataDirectory : null,
                ErrorCode = "run_id_not_confirmed",
                ErrorMessage = "The Dashboard did not confirm publication of the requested run ID before the startup timeout."
            });
        }

        if (ErrorCode is { } errorCode)
        {
            throw new DashboardRunStartupException(errorCode, RequestedRunId, ReportedDataDirectory, ErrorMessage);
        }
    }

    public void Dispose()
    {
        _publication.TrySetCanceled();
    }
}

/// <summary>
/// A typed requested-run failure that must terminate AppHost startup.
/// </summary>
internal sealed class DashboardRunStartupException(string errorCode, string? runId, string? dataDirectory, string? message)
    : DistributedApplicationException(message ?? "Dashboard run publication failed.")
{
    public string ErrorCode { get; } = errorCode;
    public string? RunId { get; } = runId;
    public string? DataDirectory { get; } = dataDirectory;
}

/// <summary>
/// The locally observed Dashboard startup result.
/// </summary>
internal sealed record DashboardStartupStatus
{
    public string? RunId { get; init; }
    public string? DataDirectory { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}
