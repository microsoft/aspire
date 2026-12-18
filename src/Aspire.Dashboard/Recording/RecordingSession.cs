// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security.Cryptography;
using System.Text;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Shared;
using Aspire.Shared.Recording;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Recording;

/// <summary>
/// Owns a headless recording: reports its state, stops it on request, and writes its store to the output file.
/// </summary>
internal sealed class RecordingSession
{
    private readonly DashboardDataSourcePool _dataSourcePool;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RecordingSession> _logger;
    private readonly byte[] _controlApiKeyBytes;
    private string? _controlUrl;
    private string? _otlpGrpcUrl;
    private string? _otlpHttpUrl;

    public RecordingSession(
        IOptions<DashboardOptions> options,
        DashboardDataSourcePool dataSourcePool,
        IHostApplicationLifetime lifetime,
        TimeProvider timeProvider,
        ILogger<RecordingSession> logger)
    {
        Options = options.Value.Recording;
        _dataSourcePool = dataSourcePool;
        _lifetime = lifetime;
        _timeProvider = timeProvider;
        _logger = logger;
        _controlApiKeyBytes = Encoding.UTF8.GetBytes(Options.ControlApiKey ?? string.Empty);
        StartedAt = timeProvider.GetUtcNow();
        // GetFullPath keeps a trailing separator. Trim it so the staging directory, derived by appending a suffix, is a
        // sibling of the output (`recording.<suffix>.tmp`) rather than a child of it (`recording/.<suffix>.tmp`).
        OutputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.OutputPath!));
    }

    public RecordingOptions Options { get; }

    public string OutputPath { get; }

    public DateTimeOffset StartedAt { get; }

    internal TelemetryStorageBudget Budget => GetRepository(_dataSourcePool.Current).StorageBudget
        ?? throw new InvalidOperationException("The recording's telemetry store has no size budget.");

    // A recording always runs on the SQLite store: the size budget and the paged export are features of it.
    private static SqliteTelemetryRepository GetRepository(DashboardDataSourcePool.Lease lease) =>
        lease.TelemetryRepository as SqliteTelemetryRepository
            ?? throw new InvalidOperationException("The recording's telemetry store isn't a SQLite store.");

    public bool IsValidControlApiKey(string? apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || _controlApiKeyBytes.Length == 0)
        {
            return false;
        }

        // Compare in constant time so the response time doesn't reveal how much of a guessed key matched.
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(apiKey), _controlApiKeyBytes);
    }

    /// <summary>
    /// Records the resolved endpoints and publishes the state file, which is the CLI's signal that the recorder is ready.
    /// </summary>
    public void OnStarted(string? controlUrl, string? otlpGrpcUrl, string? otlpHttpUrl)
    {
        _controlUrl = controlUrl;
        _otlpGrpcUrl = otlpGrpcUrl;
        _otlpHttpUrl = otlpHttpUrl;

        _logger.LogInformation("Recording telemetry to {OutputPath}. Size limit: {MaxSizeBytes} bytes ({WhenFull} when full).",
            OutputPath, Options.MaxSizeBytes, Options.WhenFull);

        WriteState(CreateState(RecordingConstants.StatusRecording));
    }

    public void RequestStop()
    {
        _logger.LogInformation("Recording stop requested.");
        _lifetime.StopApplication();
    }

    /// <summary>
    /// Stops ingestion and writes the store to the output directory.
    /// </summary>
    public async Task FinalizeAsync(CancellationToken cancellationToken)
    {
        var lease = _dataSourcePool.Current;
        var budget = Budget;

        // Reject telemetry that arrives from now on, then wait for writes that are already running to commit, so the
        // store doesn't change while it's written out. Waiting is done by taking and releasing the write lock.
        budget.Close();
        using (await lease.Database.WriteLock.LockAsync(cancellationToken).ConfigureAwait(false))
        {
        }

        // Write into a sibling directory and rename it into place once it's complete, so an interrupted write never
        // leaves a partial recording at the path the user asked for. A rename within one parent directory is atomic, so
        // the staging directory must be next to the output rather than in the system temp directory. Its name is
        // random so it never collides with (and never deletes) a user's directory or another recorder's staging output.
        var temporaryPath = $"{OutputPath}.{Path.GetRandomFileName()}.tmp";
        var createdTemporaryDirectory = false;
        try
        {
            if (Directory.Exists(temporaryPath))
            {
                throw new IOException($"The staging directory '{temporaryPath}' already exists.");
            }

            // Recordings can hold sensitive telemetry (headers, connection details, log messages), so keep them
            // owner-only like the dashboard's own data directory. Users who share a recording can widen access.
            DirectoryHelper.CreateWithOwnerOnlyPermissions(temporaryPath);
            createdTemporaryDirectory = true;
            await RecordingJsonLinesWriter.WriteAsync(GetRepository(lease), temporaryPath, CreateManifest(budget), cancellationToken).ConfigureAwait(false);

            // The CLI refuses a non-empty output directory before recording starts, and users may create an empty one
            // ahead of time. Anything that appeared there since is left alone rather than overwritten.
            if (Directory.Exists(OutputPath))
            {
                if (Directory.EnumerateFileSystemEntries(OutputPath).Any())
                {
                    throw new IOException($"The recording directory '{OutputPath}' isn't empty.");
                }

                Directory.Delete(OutputPath);
            }

            Directory.Move(temporaryPath, OutputPath);

            var state = CreateState(RecordingConstants.StatusCompleted);
            state.OutputSizeBytes = Directory.EnumerateFiles(OutputPath).Sum(path => new FileInfo(path).Length);
            WriteState(state);

            _logger.LogInformation("Recording written to {OutputPath} ({OutputSizeBytes} bytes).", OutputPath, state.OutputSizeBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write the recording to {OutputPath}.", OutputPath);
            if (createdTemporaryDirectory)
            {
                DeleteDirectoryIfExists(temporaryPath);
            }

            var state = CreateState(RecordingConstants.StatusFailed);
            state.Error = ex.Message;
            WriteState(state);
            throw;
        }
    }

    private RecordingManifest CreateManifest(TelemetryStorageBudget budget) => new()
    {
        AspireVersion = AssemblyVersionHelper.GetInformationalVersion(typeof(RecordingSession).Assembly),
        StartedAt = StartedAt,
        EndedAt = _timeProvider.GetUtcNow(),
        WhenFull = Options.WhenFull.ToString(),
        MaxSizeBytes = Options.MaxSizeBytes,
        Statistics = CreateStatistics(budget)
    };

    private RecordingState CreateState(string status) => new()
    {
        Status = status,
        ProcessId = Environment.ProcessId,
        OutputPath = OutputPath,
        WhenFull = Options.WhenFull.ToString(),
        MaxSizeBytes = Options.MaxSizeBytes,
        StartedAt = StartedAt,
        EndedAt = status == RecordingConstants.StatusRecording ? null : _timeProvider.GetUtcNow(),
        ControlUrl = _controlUrl,
        ControlApiKey = Options.ControlApiKey,
        LauncherProcessId = Options.LauncherProcessId,
        OtlpGrpcUrl = _otlpGrpcUrl,
        OtlpHttpUrl = _otlpHttpUrl,
        Statistics = status == RecordingConstants.StatusRecording ? null : CreateStatistics(Budget)
    };

    private static RecordingStatistics CreateStatistics(TelemetryStorageBudget budget) => new()
    {
        UsedBytes = budget.UsedBytes,
        ReceivedSpans = budget.ReceivedSpans,
        ReceivedLogs = budget.ReceivedLogs,
        ReceivedMetricPoints = budget.ReceivedMetricPoints,
        Truncated = budget.IsTruncated,
        DroppedSpans = budget.DroppedSpans,
        DroppedLogs = budget.DroppedLogs,
        DroppedMetricPoints = budget.DroppedMetricPoints,
        EvictedTraces = budget.EvictedTraces,
        EvictedLogs = budget.EvictedLogs,
        EvictedMetricPoints = budget.EvictedMetricPoints
    };

    private void WriteState(RecordingState state)
    {
        if (string.IsNullOrEmpty(Options.StateFilePath))
        {
            return;
        }

        try
        {
            RecordingStateFile.Write(Options.StateFilePath, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The state file only helps the CLI follow the recording. Failing to write it mustn't lose the recording.
            _logger.LogWarning(ex, "Failed to write the recording state file {StateFilePath}.", Options.StateFilePath);
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
