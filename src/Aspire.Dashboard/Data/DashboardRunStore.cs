// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Shared;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Data;

/// <summary>
/// Provides discovered dashboard runs.
/// </summary>
public interface IDashboardRunStore
{
    /// <summary>
    /// Gets a value indicating whether historical dashboard runs can be selected.
    /// </summary>
    bool SupportsRunSelection { get; }

    /// <summary>
    /// Gets the current and historical dashboard runs that have not been pruned.
    /// </summary>
    /// <returns>The discovered dashboard runs.</returns>
    IReadOnlyList<DashboardRunDescriptor> GetRuns();

    /// <summary>
    /// Gets the current dashboard run.
    /// </summary>
    /// <returns>The current dashboard run.</returns>
    DashboardRunDescriptor GetCurrentRun();

    /// <summary>
    /// Gets the dashboard run with the specified ID.
    /// </summary>
    /// <param name="runId">The ID of the dashboard run.</param>
    /// <param name="onlyCompatible"><see langword="true"/> to return only runs compatible with the current dashboard version; otherwise, <see langword="false"/>.</param>
    /// <returns>The dashboard run, or <see langword="null"/> when the run is not available.</returns>
    DashboardRunDescriptor? GetRunById(string runId, bool onlyCompatible);

    /// <summary>
    /// Pins or unpins the specified dashboard run.
    /// </summary>
    /// <param name="run">The dashboard run to update.</param>
    /// <param name="isPinned"><see langword="true"/> to pin the dashboard run; <see langword="false"/> to unpin it.</param>
    void SetRunPinned(DashboardRunDescriptor run, bool isPinned);

    /// <summary>
    /// Attempts to acquire a lease that keeps the specified dashboard run available while it is selected.
    /// </summary>
    /// <param name="run">The dashboard run to lease.</param>
    /// <returns>A lease for the dashboard run, or <see langword="null"/> when the run is no longer available.</returns>
    IDisposable? TryAcquireRunLease(DashboardRunDescriptor run);

    /// <summary>
    /// Publishes the current dashboard run so it can be discovered by future dashboard processes.
    /// </summary>
    void PublishRun();

    /// <summary>
    /// Deletes dashboard runs beyond the retention limit and abandoned run lock files.
    /// </summary>
    void PruneExpiredRuns();
}

internal sealed class DashboardRunStore : IDashboardRunStore, IDisposable
{
    private const string TemporaryDirectoryPrefix = "aspire-dashboard-";

    private static readonly TimeSpan s_minimumLockAge = TimeSpan.FromDays(1);

    // Collisions only happen when dashboards start within the same few milliseconds, so a handful of attempts is
    // normally enough. The bound stops an unwritable runs directory, where every lock attempt fails, from looping forever.
    internal const int MaxRunIdAttempts = 1000;

    internal const string DatabaseFileName = "dashboard.db";
    internal const int MaxApplicationDirectoryNameLength = 80;
    internal const int MaxRuns = 10;
    internal const int SchemaVersion = DashboardSqliteDatabase.SchemaVersion;

    private static readonly DashboardRunHistoryJsonContext s_jsonContext = DashboardRunHistory.MetadataJson;

    private readonly string? _runsDirectory;
    private readonly string? _metadataPath;
    private readonly string _applicationMarkerFileName;
    private readonly string? _temporaryDirectory;
    private readonly FileLock? _runLock;
    private readonly bool _createdRun;
    private DashboardRunMetadata _metadata;
    private readonly ILogger<DashboardRunStore> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string> _deleteRunDirectory;
    private readonly Lazy<IReadOnlyList<DashboardRunDescriptor>> _runs;
    private readonly object _runStateLock = new();
    private bool _metadataPublished;
    internal string DataDirectory { get; }

    public DashboardRunStore(IOptions<DashboardOptions> options, ILogger<DashboardRunStore> logger, TimeProvider timeProvider, ITemporaryStorage temporaryStorage)
        : this(options, logger, timeProvider, temporaryStorage, static directory => Directory.Delete(directory, recursive: true))
    {
    }

    internal DashboardRunStore(
        IOptions<DashboardOptions> options,
        ILogger<DashboardRunStore> logger,
        TimeProvider timeProvider,
        ITemporaryStorage temporaryStorage,
        Action<string> deleteRunDirectory)
    {
        _logger = logger;
        _timeProvider = timeProvider;
        _deleteRunDirectory = deleteRunDirectory;
        DataDirectory = DashboardRunHistory.GetDataRoot(options.Value.Data.Directory);
        var applicationName = options.Value.GetApplicationNameOrDefault();
        _applicationMarkerFileName = GetApplicationDirectoryName(applicationName);
        var startedAt = timeProvider.GetUtcNow();
        var runId = FormatRunId(startedAt);
        var requestedId = options.Value.Run.RunId;
        if (!string.IsNullOrEmpty(requestedId))
        {
            DashboardRunHistory.ValidateRunId(requestedId);
            runId = requestedId;
        }
        PersistenceMode = options.Value.Data.PersistenceMode;
        if (requestedId is { Length: > 0 } && PersistenceMode is not (DashboardPersistenceMode.Run or DashboardPersistenceMode.Resume))
        {
            throw new InvalidOperationException("A requested Dashboard run ID requires Run or Resume persistence.");
        }

        DashboardRunMetadata? resumedMetadata = null;
        // Persistent data can contain environment variables, telemetry, and console logs. Restrict the
        // persistence directory so the database, WAL, shared-memory, and metadata files aren't exposed
        // to other local users even when the data root was created with a permissive umask.
        switch (PersistenceMode)
        {
            case DashboardPersistenceMode.None:
                // CreateTempSubdirectory uses owner-only permissions (0700) on Unix and inherits the
                // current user's temporary directory ACL on Windows.
                _temporaryDirectory = temporaryStorage.CreateTempSubdirectory(TemporaryDirectoryPrefix).FullName;
                CurrentWorkingDirectory = _temporaryDirectory;
                DatabasePath = Path.Combine(CurrentWorkingDirectory, DatabaseFileName);
                _runLock = OpenRunLock(CurrentWorkingDirectory);
                DeleteAbandonedTemporaryDirectories(deleteRunDirectory);
                break;
            case DashboardPersistenceMode.Run:
                _runsDirectory = GetRunsDirectory(options.Value.Data.Directory);
                DirectoryHelper.CreateWithOwnerOnlyPermissions(_runsDirectory);
                var runLock = CreateNewRunDirectory(DataDirectory, _runsDirectory, requestedId is { Length: > 0 } ? requestedId : null, ref startedAt, out runId);
                CurrentWorkingDirectory = Path.Combine(_runsDirectory, runId);
                DatabasePath = Path.Combine(CurrentWorkingDirectory, DatabaseFileName);
                try
                {
                    File.WriteAllText(Path.Combine(CurrentWorkingDirectory, _applicationMarkerFileName), string.Empty);
                    _runLock = runLock;
                    _createdRun = true;
                }
                catch
                {
                    if (Directory.Exists(CurrentWorkingDirectory))
                    {
                        deleteRunDirectory(CurrentWorkingDirectory);
                    }
                    runLock.Dispose();
                    throw;
                }
                _metadataPath = Path.Combine(CurrentWorkingDirectory, "run.json");
                break;
            case DashboardPersistenceMode.Resume when requestedId is { Length: > 0 }:
                _runsDirectory = GetRunsDirectory(DataDirectory);
                (_runLock, resumedMetadata, CurrentWorkingDirectory) = ReopenRetainedRun(_runsDirectory, requestedId);
                DatabasePath = Path.Combine(CurrentWorkingDirectory, DatabaseFileName);
                _metadataPath = Path.Combine(CurrentWorkingDirectory, "run.json");
                _applicationMarkerFileName = GetApplicationDirectoryName(DashboardOptions.GetApplicationNameOrDefault(resumedMetadata.ApplicationName));
                break;
            case DashboardPersistenceMode.Resume:
                var resumesDirectory = GetResumesDirectory(options.Value.Data.Directory);
                DirectoryHelper.CreateWithOwnerOnlyPermissions(resumesDirectory);
                CurrentWorkingDirectory = Path.Combine(resumesDirectory, _applicationMarkerFileName);
                DatabasePath = Path.Combine(CurrentWorkingDirectory, DatabaseFileName);
                DirectoryHelper.CreateWithOwnerOnlyPermissions(CurrentWorkingDirectory);
                var resumeRunLock = OpenRequiredRunLock(
                    CurrentWorkingDirectory,
                    $"Dashboard data for application '{applicationName}' is already in use by another dashboard process. Database path: '{DatabasePath}'.");
                try
                {
                    if (!File.Exists(DatabasePath))
                    {
                        _logger.LogDebug("Creating dashboard database at '{DatabasePath}'.", DatabasePath);
                    }
                    else if (!DashboardSqliteDatabase.IsCompatible(DatabasePath))
                    {
                        _logger.LogInformation(
                            "Existing dashboard database at '{DatabasePath}' is incompatible with schema version {SchemaVersion} and will be replaced.",
                            DatabasePath,
                            SchemaVersion);
                        DeleteDatabaseFiles(DatabasePath);
                    }
                    else
                    {
                        _logger.LogDebug("Resuming dashboard database at '{DatabasePath}'.", DatabasePath);
                    }

                    _runLock = resumeRunLock;
                }
                catch
                {
                    resumeRunLock.Dispose();
                    throw;
                }
                break;
            default:
                throw new InvalidOperationException($"Unexpected dashboard persistence mode: {PersistenceMode}");
        }

        _metadata = resumedMetadata ?? new DashboardRunMetadata
        {
            SchemaVersion = SchemaVersion,
            RunId = runId,
            StartedAtUtc = startedAt,
            ApplicationName = applicationName,
            DatabaseFileName = Path.GetFileName(DatabasePath),
            Metadata = options.Value.Run.Metadata
        };
        _runs = new(LoadRuns);

        _logger.LogDebug(
            "Dashboard run store initialized with persistence mode '{PersistenceMode}'. Current working directory: '{CurrentWorkingDirectory}'. Database path: '{DatabasePath}'.",
            PersistenceMode,
            CurrentWorkingDirectory,
            DatabasePath);
    }

    private void DeleteAbandonedTemporaryDirectories(Action<string> deleteRunDirectory)
    {
        var temporaryRoot = Directory.GetParent(CurrentWorkingDirectory)!.FullName;
        foreach (var directory in Directory.EnumerateDirectories(temporaryRoot, $"{TemporaryDirectoryPrefix}*"))
        {
            if (string.Equals(directory, CurrentWorkingDirectory, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(directory, DatabaseFileName)))
            {
                continue;
            }

            using var runLock = TryOpenRunLock(directory);
            if (runLock is null)
            {
                continue;
            }

            try
            {
                deleteRunDirectory(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to delete abandoned dashboard temporary directory '{RunDirectory}'. The directory may still be in use by another dashboard process.",
                    directory);
            }
        }

        DeleteUnheldLocks(
            temporaryRoot,
            $"{TemporaryDirectoryPrefix}*.lock",
            GetRunLockPath(CurrentWorkingDirectory));
    }

    private void DeleteUnheldLocks(string directory, string searchPattern, string currentLockPath)
    {
        var lockCutoff = _timeProvider.GetUtcNow().UtcDateTime - s_minimumLockAge;
        foreach (var lockPath in Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(lockPath, currentLockPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DateTime lastWriteTimeUtc;
            try
            {
                lastWriteTimeUtc = File.GetLastWriteTimeUtc(lockPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Permissions can change after enumeration, or a matching lock in the shared temporary root may
                // belong to another user. Lock cleanup is best effort and must not prevent dashboard startup.
                continue;
            }

            if (lastWriteTimeUtc > lockCutoff)
            {
                // On Unix, another process can observe a newly created lock file before FileStream has applied its
                // exclusive lock. Delay cleanup so initialization has ample time to establish ownership.
                continue;
            }

            // Acquiring the lock proves no dashboard process currently owns it. FileLock uses DeleteOnClose,
            // so disposing a successfully acquired stale lock removes the file while active locks remain untouched.
            using var runLock = FileLock.TryAcquire(lockPath);
        }
    }

    public string CurrentWorkingDirectory { get; }
    public string DatabasePath { get; }
    public string RunId => _metadata.RunId;
    public DashboardPersistenceMode PersistenceMode { get; }
    public bool SupportsRunSelection => _runsDirectory is not null;

    public IReadOnlyList<DashboardRunDescriptor> GetRuns() =>
        _runs.Value.Where(run => !run.IsPruned).ToArray();

    public DashboardRunDescriptor GetCurrentRun() => GetRuns().Single(run => run.IsCurrent);

    internal DashboardRunDescriptor? FindApiRun(string runId)
    {
        DashboardRunHistory.ValidateRunId(runId);
        if (string.Equals(RunId, runId, StringComparison.OrdinalIgnoreCase))
        {
            return GetCurrentRun();
        }
        var directory = DashboardRunHistory.FindRunDirectory(DataDirectory, runId);
        var metadata = directory is null ? null : DashboardRunHistory.ReadMetadata(directory);

        return metadata is null ? null : CreateDescriptor(metadata, directory!, isCurrent: false);
    }

    public DashboardRunDescriptor? GetRunById(string runId, bool onlyCompatible) =>
        GetRuns().SingleOrDefault(run =>
            (!onlyCompatible || run.IsCompatible) &&
            string.Equals(run.RunId, runId, StringComparison.Ordinal));

    public void SetRunPinned(DashboardRunDescriptor run, bool isPinned)
    {
        var storedRun = GetRunById(run.RunId, onlyCompatible: false);
        if (storedRun is null)
        {
            throw new InvalidOperationException($"Dashboard run '{run.RunId}' is no longer available.");
        }

        var runDirectory = Path.GetDirectoryName(storedRun.DatabasePath)!;
        lock (_runStateLock)
        {
            // The current run has the store's lifetime lock, and a selected historical run has a lease.
            // Only an unselected historical run needs a temporary lock while its metadata is updated.
            using var runLock = storedRun.IsCurrent || storedRun.IsLeased
                ? null
                : TryOpenRunLock(runDirectory)
                    ?? throw new InvalidOperationException($"Dashboard run '{storedRun.RunId}' is no longer available.");
            UpdatePinnedState(storedRun, runDirectory, isPinned);
        }
    }

    private void UpdatePinnedState(DashboardRunDescriptor run, string runDirectory, bool isPinned)
    {
        var metadataPath = Path.Combine(runDirectory, "run.json");
        var metadata = JsonSerializer.Deserialize(File.ReadAllText(metadataPath), s_jsonContext.DashboardRunMetadata);
        if (metadata?.SchemaVersion != run.SchemaVersion ||
            !string.Equals(metadata.RunId, run.RunId, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Dashboard run metadata for '{run.RunId}' is invalid.");
        }

        var updatedMetadata = metadata with { IsPinned = isPinned };
        WriteMetadata(updatedMetadata, metadataPath);
        if (string.Equals(run.RunId, RunId, StringComparison.Ordinal))
        {
            _metadata = updatedMetadata;
        }

        run.IsPinned = isPinned;
    }

    public void PublishRun()
    {
        lock (_runStateLock)
        {
            if (_metadataPath is null || _metadataPublished)
            {
                return;
            }

            WriteMetadata(_metadata);
            _metadataPublished = true;
            // Hosting consumes this structured event as its startup handshake. Announce only
            // after run.json has been published so the reported run is already discoverable.
            _logger.LogInformation(new EventId(DashboardRunHistory.PublicationLogEventId, nameof(PublishRun)),
                "Dashboard run published: {runId}. Data directory: {dataDirectory}.", RunId, DataDirectory);
        }
    }

    /// <summary>
    /// Deletes run directories beyond the retention limit and abandoned run lock files.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="PublishRun"/> because pruning walks every run directory, takes a cross-process
    /// lock on each, and recursively deletes it. On a slow or contended file system it can take a long time, so
    /// pruning is background housekeeping and must not hold up the dashboard accepting requests.
    /// </remarks>
    public void PruneExpiredRuns()
    {
        if (!_metadataPublished || _runsDirectory is null || !Directory.Exists(_runsDirectory))
        {
            return;
        }

        PruneRuns(_deleteRunDirectory);
        DeleteUnheldLocks(_runsDirectory, "*.lock", GetRunLockPath(CurrentWorkingDirectory));
    }

    public IDisposable? TryAcquireRunLease(DashboardRunDescriptor run)
    {
        var storedRun = GetRunById(run.RunId, onlyCompatible: true);
        if (storedRun is null)
        {
            return null;
        }

        var runDirectory = Path.GetDirectoryName(storedRun.DatabasePath)!;
        lock (_runStateLock)
        {
            var runLock = TryOpenRunLock(runDirectory);
            if (runLock is null)
            {
                return null;
            }

            storedRun.IsLeased = true;
            return new RunLease(this, storedRun, runLock);
        }
    }

    private IReadOnlyList<DashboardRunDescriptor> LoadRuns()
    {
        var runs = new List<DashboardRunDescriptor>
        {
            CreateDescriptor(_metadata, CurrentWorkingDirectory, isCurrent: true)
        };

        if (SupportsRunSelection && Directory.Exists(_runsDirectory))
        {
            foreach (var directory in Directory.EnumerateDirectories(_runsDirectory))
            {
                if (string.Equals(directory, CurrentWorkingDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Each run has an empty file named with its application directory key. Checking that marker first
                // avoids opening and deserializing run.json for every other application in the shared runs directory.
                if (!File.Exists(Path.Combine(directory, _applicationMarkerFileName)))
                {
                    continue;
                }

                var metadataPath = Path.Combine(directory, "run.json");
                try
                {
                    var metadata = JsonSerializer.Deserialize(File.ReadAllText(metadataPath), s_jsonContext.DashboardRunMetadata);
                    if (metadata is not null)
                    {
                        var run = CreateDescriptor(metadata, directory, isCurrent: false);
                        if (run.IsCompatible)
                        {
                            // Filter out in-progress runs that are owned by other Dashboard instances.
                            using var runLock = TryOpenRunLock(directory);
                            run.IsSelectable = runLock is not null;
                        }
                        else
                        {
                            run.IsSelectable = false;
                        }

                        runs.Add(run);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Ignore incomplete or unreadable run metadata.
                }
            }
        }

        var orderedRuns = runs
            .OrderByDescending(run => run.IsCurrent)
            .ThenByDescending(run => run.IsPinned)
            .ThenByDescending(run => run.StartedAtUtc)
            .ToArray();
        _logger.LogDebug(
            "Dashboard run discovery completed in directory '{RunsDirectory}'. Run count: {RunCount}. Run IDs: {RunIds}.",
            _runsDirectory ?? CurrentWorkingDirectory,
            orderedRuns.Length,
            string.Join(", ", orderedRuns.Select(run => run.RunId)));

        return orderedRuns;
    }

    public void Dispose()
    {
        try
        {
            if (_metadataPublished)
            {
                WriteMetadata(_metadata with { EndedAtUtc = _timeProvider.GetUtcNow(), CleanShutdown = true });
            }
            else if (_temporaryDirectory is not null && Directory.Exists(_temporaryDirectory))
            {
                Directory.Delete(_temporaryDirectory, recursive: true);
            }
            else if (_createdRun && Directory.Exists(CurrentWorkingDirectory))
            {
                // Only a newly created run can be deleted when startup fails before publication.
                _deleteRunDirectory(CurrentWorkingDirectory);
            }
        }
        finally
        {
            _runLock?.Dispose();
        }
    }

    private void WriteMetadata(DashboardRunMetadata metadata) => WriteMetadata(metadata, _metadataPath!);

    private (FileLock Lock, DashboardRunMetadata Metadata, string Directory) ReopenRetainedRun(string runsDirectory, string runId)
    {
        if (!Directory.Exists(runsDirectory))
        {
            throw RunNotFound();
        }

        FileLock runLock;
        try
        {
            runLock = OpenRunLock(Path.Combine(runsDirectory, runId));
        }
        catch (IOException ex) when (DashboardRunHistory.IsLockContention(ex))
        {
            throw new InvalidOperationException($"Dashboard run '{runId}' in '{DataDirectory}' is already in use and cannot be resumed.", ex);
        }

        try
        {
            // Resolve the original spelling after taking the shared, case-insensitive lock.
            var directory = DashboardRunHistory.FindRunDirectory(DataDirectory, runId) ?? throw RunNotFound();
            var metadata = DashboardRunHistory.ReadMetadata(directory) ?? throw RunNotFound();
            if (metadata.SchemaVersion != SchemaVersion || !DashboardSqliteDatabase.IsCompatible(Path.Combine(directory, DatabaseFileName)))
            {
                throw new InvalidOperationException($"Dashboard run '{runId}' in '{DataDirectory}' has a missing or incompatible database and cannot be resumed.");
            }

            return (runLock, metadata with { EndedAtUtc = null, CleanShutdown = false }, directory);
        }
        catch
        {
            runLock.Dispose();
            throw;
        }

        InvalidOperationException RunNotFound() => new($"Dashboard run '{runId}' is missing from '{DataDirectory}' and cannot be resumed.");
    }

    private static void WriteMetadata(DashboardRunMetadata metadata, string metadataPath)
    {
        // Write to a sibling temp file and rename over the target. Overwriting run.json in place means a
        // crash or power loss part-way through leaves a truncated file and the run becomes unreadable on
        // the next start. A rename within the same directory is atomic on both Windows and Unix.
        var temporaryPath = $"{metadataPath}.tmp";

        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(metadata, s_jsonContext.DashboardRunMetadata));
            File.Move(temporaryPath, metadataPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best effort. A leftover temp file doesn't affect run discovery, which only reads run.json.
            }

            throw;
        }
    }

    private void PruneRuns(Action<string> deleteRunDirectory)
    {
        foreach (var run in _runs.Value.Where(run => !run.IsPinned).Skip(MaxRuns))
        {
            var directory = Path.GetDirectoryName(run.DatabasePath)!;
            using var runLock = TryOpenRunLock(directory);
            // Pinning can happen after the candidate list is created. Recheck while holding the same lock used by
            // SetRunPinned so a successful pin always completes before pruning decides whether to delete the run.
            if (runLock is null || IsPinnedRunDirectory(directory))
            {
                continue;
            }

            try
            {
                deleteRunDirectory(directory);
                run.IsPruned = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to delete expired dashboard run directory '{RunDirectory}'. The directory may still be in use by another dashboard process.",
                    directory);
            }
        }
    }

    private static bool IsPinnedRunDirectory(string runDirectory)
    {
        try
        {
            var metadataPath = Path.Combine(runDirectory, "run.json");
            return JsonSerializer.Deserialize(File.ReadAllText(metadataPath), s_jsonContext.DashboardRunMetadata)?.IsPinned == true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Run metadata is written locally by DashboardRunStore and is assumed to be reliable during normal usage.
            // Treat unreadable metadata as unpinned so incomplete or abandoned run directories can still be pruned.
            return false;
        }
    }

    // Format invariantly. This value is a durable directory name and the ordinal sort key used by
    // PruneRuns, so a non-Gregorian current culture (th-TH, ar-SA) would produce IDs that sort
    // against previous runs incorrectly and let retention delete newer runs.
    private static string FormatRunId(DateTimeOffset startedAt) =>
        startedAt.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// Claims a run ID that no other dashboard process has used and creates its directory.
    /// </summary>
    /// <remarks>
    /// Dashboards started in the same millisecond, such as AppHosts started together, resolve the same run ID.
    /// Taking the run lock before creating the directory makes the claim atomic across processes, and requiring the
    /// directory to be new prevents adopting an earlier run's data. On a collision the start time advances by one
    /// millisecond, which keeps the ID format and the chronological ordinal ordering used by pruning.
    /// A caller-requested run ID is never advanced: any collision throws <see cref="DashboardRunIdAlreadyExistsException"/>.
    /// </remarks>
    private static FileLock CreateNewRunDirectory(string dataDirectory, string runsDirectory, string? requestedRunId, ref DateTimeOffset startedAt, out string runId)
    {
        Exception? lastLockException = null;
        for (var attempt = 1; ; attempt++)
        {
            runId = requestedRunId ?? FormatRunId(startedAt);
            var runDirectory = Path.Combine(runsDirectory, runId);
            FileLock? runLock = null;
            try
            {
                // Every writer, lease and pruner uses the same uppercase adjacent lock, including on case-sensitive filesystems.
                runLock = OpenRunLock(runDirectory);
            }
            catch (IOException exception) when (requestedRunId is not null && DashboardRunHistory.IsLockContention(exception))
            {
                throw new DashboardRunIdAlreadyExistsException(runId, dataDirectory, exception);
            }
            catch (Exception exception) when (requestedRunId is null && exception is IOException or UnauthorizedAccessException)
            {
                // Usually another dashboard holds the lock, but this can also be a disk or permission error.
                lastLockException = exception;
            }

            if (runLock is not null)
            {
                // History lookups match run IDs case-insensitively, so a directory differing only by case is also a collision.
                if (DashboardRunHistory.FindRunDirectory(dataDirectory, runId) is null)
                {
                    try
                    {
                        // Assume that if the run directory can be created, then files in the run directory can be written as well.
                        Directory.CreateDirectory(runDirectory);
                        return runLock;
                    }
                    catch
                    {
                        runLock.Dispose();
                        throw;
                    }
                }

                runLock.Dispose();
                if (requestedRunId is not null)
                {
                    throw new DashboardRunIdAlreadyExistsException(runId, dataDirectory);
                }
            }

            if (attempt >= MaxRunIdAttempts)
            {
                throw new InvalidOperationException(
                    $"Could not allocate a dashboard run in '{runsDirectory}' after {MaxRunIdAttempts} attempts. Each candidate run ID was locked by another dashboard process, already existed, or its lock could not be acquired. Last candidate: '{runId}'.",
                    lastLockException);
            }

            startedAt = startedAt.AddMilliseconds(1);
        }
    }

    private static FileLock OpenRunLock(string runDirectory)
    {
        // Keep the lock beside the run directory so pruning can hold it while recursively deleting the directory on Windows.
        return FileLock.Acquire(GetRunLockPath(runDirectory));
    }

    private static FileLock OpenRequiredRunLock(string runDirectory, string errorMessage)
    {
        try
        {
            return OpenRunLock(runDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(errorMessage, exception);
        }
    }

    private static FileLock? TryOpenRunLock(string runDirectory)
    {
        var runLock = FileLock.TryAcquire(GetRunLockPath(runDirectory));
        if (runLock is null)
        {
            return null;
        }

        // The lock file is adjacent to the run directory, so OpenOrCreate can recreate it after pruning has already
        // deleted the directory. Check after acquiring the lock to avoid racing with a cooperating pruner.
        if (!Directory.Exists(runDirectory))
        {
            runLock.Dispose();
            return null;
        }

        return runLock;
    }

    internal static string GetRunLockPath(string runDirectory) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(runDirectory)), "runs", StringComparison.Ordinal)
            ? DashboardRunHistory.GetRunLockPath(runDirectory)
            : $"{runDirectory}.lock";

    private static DashboardRunDescriptor CreateDescriptor(DashboardRunMetadata metadata, string runDirectory, bool isCurrent)
    {
        return new DashboardRunDescriptor(
            metadata.RunId,
            metadata.SchemaVersion,
            metadata.StartedAtUtc,
            metadata.EndedAtUtc,
            metadata.CleanShutdown,
            // Older runs can contain an unset or blank name despite using the default application's disk key.
            DashboardOptions.GetApplicationNameOrDefault(metadata.ApplicationName),
            Path.Combine(runDirectory, metadata.DatabaseFileName),
            isCurrent)
        {
            IsPinned = metadata.IsPinned
        };
    }

    internal static string GetApplicationDirectory(string? dataRoot, string applicationName)
    {
        return Path.Combine(GetResumesDirectory(dataRoot), GetApplicationDirectoryName(applicationName));
    }

    internal static string GetRunsDirectory(string? dataRoot) => Path.Combine(GetDataRoot(dataRoot), "runs");

    internal static string GetResumesDirectory(string? dataRoot) => Path.Combine(GetDataRoot(dataRoot), "resumes");

    private static string GetDataRoot(string? dataRoot) => DashboardRunHistory.GetDataRoot(dataRoot);

    private static void DeleteDatabaseFiles(string databasePath)
    {
        foreach (var path in new[] { databasePath, $"{databasePath}-wal", $"{databasePath}-shm" })
        {
            File.Delete(path);
        }
    }

    internal static string GetApplicationDirectoryName(string applicationName)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationName);

        const int hashLength = 16;
        const int separatorLength = 1;
        var maxPrefixLength = MaxApplicationDirectoryNameLength - separatorLength - hashLength;
        var prefixBuilder = new StringBuilder(Math.Min(applicationName.Length, maxPrefixLength));

        foreach (var character in applicationName)
        {
            if (prefixBuilder.Length == maxPrefixLength)
            {
                break;
            }

            prefixBuilder.Append(character is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_'
                ? character
                : '-');
        }

        var prefix = prefixBuilder.ToString().Trim('-', '_');
        if (prefix.Length == 0)
        {
            prefix = "dashboard";
        }

        var hash = Convert.ToHexString(XxHash3.Hash(Encoding.UTF8.GetBytes(applicationName))).ToLowerInvariant();
        return $"{prefix}-{hash}";
    }

    private sealed class RunLease(DashboardRunStore owner, DashboardRunDescriptor run, FileLock runLock) : IDisposable
    {
        private FileLock? _runLock = runLock;

        public void Dispose()
        {
            lock (owner._runStateLock)
            {
                var runLock = Interlocked.Exchange(ref _runLock, null);
                if (runLock is not null)
                {
                    try
                    {
                        runLock.Dispose();
                    }
                    finally
                    {
                        run.IsLeased = false;
                    }
                }
            }

            GC.SuppressFinalize(this);
        }
    }

}

/// <summary>
/// Describes a discovered dashboard run.
/// </summary>
/// <param name="RunId">The unique identifier for the dashboard run.</param>
/// <param name="SchemaVersion">The dashboard database schema version used by the run.</param>
/// <param name="StartedAtUtc">The time at which the run started.</param>
/// <param name="EndedAtUtc">The time at which the run ended, or <see langword="null"/> when it has not ended.</param>
/// <param name="CleanShutdown">A value indicating whether the run shut down cleanly.</param>
/// <param name="ApplicationName">The application name associated with the run.</param>
/// <param name="DatabasePath">The path to the dashboard database for the run.</param>
/// <param name="IsCurrent">A value indicating whether this is the current dashboard run.</param>
public sealed record DashboardRunDescriptor(
    string RunId,
    int SchemaVersion,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    bool CleanShutdown,
    string? ApplicationName,
    string DatabasePath,
    bool IsCurrent)
{
    internal bool IsCompatible => SchemaVersion == DashboardRunStore.SchemaVersion;

    /// <summary>
    /// Gets or sets a value indicating whether the dashboard run was pruned.
    /// </summary>
    public bool IsPruned { get; set; }

    internal bool IsSelectable { get; set; } = true;

    /// <summary>
    /// Gets a value indicating whether the dashboard run is pinned.
    /// </summary>
    public bool IsPinned { get; internal set; }

    internal bool IsLeased { get; set; }
}
