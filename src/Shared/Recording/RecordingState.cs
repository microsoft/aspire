// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Shared.Recording;

/// <summary>
/// Values shared by the headless recorder (the dashboard in recording mode) and <c>aspire otel record</c>.
/// </summary>
internal static class RecordingConstants
{
    /// <summary>
    /// The path of the endpoint that stops a recording. It is served on the recorder's control endpoint.
    /// </summary>
    public const string StopPath = "/api/recording/stop";

    /// <summary>
    /// The header that carries the recording's control API key.
    /// </summary>
    public const string ControlApiKeyHeaderName = "x-aspire-recording-key";

    // A recording is a directory of OTLP JSON Lines files, one per signal, plus a manifest that isn't OTLP data.
    public const string TracesFileName = "traces.jsonl";
    public const string LogsFileName = "logs.jsonl";
    public const string MetricsFileName = "metrics.jsonl";
    public const string ManifestFileName = "recording.json";

    public const string StatusRecording = "recording";
    public const string StatusCompleted = "completed";
    public const string StatusFailed = "failed";
}

/// <summary>
/// The content of a recording's state file. The recorder writes it when it starts listening and again when it has
/// written its output. The CLI reads it to show endpoints, to stop detached recordings, and to report the result.
/// </summary>
internal sealed class RecordingState
{
    public required string Status { get; set; }
    public required int ProcessId { get; set; }
    /// <summary>
    /// Gets or sets the recording directory.
    /// </summary>
    public required string OutputPath { get; set; }
    public required string WhenFull { get; set; }
    public required long MaxSizeBytes { get; set; }
    public required DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? ControlUrl { get; set; }
    public string? ControlApiKey { get; set; }

    /// <summary>
    /// Gets or sets the process ID of the attached <c>aspire otel record</c> that launched the recorder, or
    /// <see langword="null"/> for a detached recorder. While that process runs, it owns the state file: it reads the
    /// final status after the recorder exits and then deletes the file, so other CLI processes must not delete it.
    /// </summary>
    public int? LauncherProcessId { get; set; }

    /// <summary>
    /// Gets or sets when the recorder last made progress writing its output, or <see langword="null"/> before it
    /// started. The CLI keeps waiting for a recorder that makes progress, however long a large recording takes.
    /// </summary>
    public DateTimeOffset? SavingProgressAt { get; set; }

    public string? OtlpGrpcUrl { get; set; }
    public string? OtlpHttpUrl { get; set; }
    /// <summary>
    /// Gets or sets the total size of the recording's files.
    /// </summary>
    public long? OutputSizeBytes { get; set; }
    public RecordingStatistics? Statistics { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// The manifest (<c>recording.json</c>) written to a recording directory, describing how it was recorded and what
/// the size budget removed.
/// </summary>
internal sealed class RecordingManifest
{
    public required string? AspireVersion { get; set; }
    public required DateTimeOffset StartedAt { get; set; }
    public required DateTimeOffset EndedAt { get; set; }
    public required string WhenFull { get; set; }
    public required long MaxSizeBytes { get; set; }

    /// <summary>
    /// Gets the type every attribute value has in the recording's files, whatever type the app sent.
    /// </summary>
    /// <remarks>
    /// The recorder stores telemetry in the dashboard's store, which keeps attribute values as text, so an integer
    /// such as <c>http.response.status_code</c> is written as <c>{"stringValue":"500"}</c>. The manifest says so for
    /// tools that would otherwise expect the types of the OTLP/JSON files a Collector writes.
    /// </remarks>
    public string AttributeValueType { get; } = "string";

    public required RecordingStatistics Statistics { get; set; }
}

internal sealed class RecordingStatistics
{
    public long UsedBytes { get; set; }

    // Items sent to the recorder, whether they were stored or dropped. All zero means nothing sent telemetry. These
    // count arrivals: an item sent more than once (the same span ID again, for example on a retry) is counted each
    // time but stored once, so they can exceed what the recording holds even when nothing was dropped or evicted.
    public long ReceivedSpans { get; set; }
    public long ReceivedLogs { get; set; }
    public long ReceivedMetricPoints { get; set; }

    public bool Truncated { get; set; }
    public long DroppedSpans { get; set; }
    public long DroppedLogs { get; set; }
    public long DroppedMetricPoints { get; set; }
    public long EvictedTraces { get; set; }

    // The oldest spans removed from traces that were otherwise kept. Spans of evicted traces aren't counted here.
    public long EvictedSpans { get; set; }
    public long EvictedLogs { get; set; }
    public long EvictedMetricPoints { get; set; }

    // Items the store couldn't hold for reasons other than its size, such as exponential histograms, which it doesn't
    // support, or invalid data. They don't make a recording truncated: a larger size limit wouldn't have kept them.
    public long RejectedSpans { get; set; }
    public long RejectedLogs { get; set; }
    public long RejectedMetricPoints { get; set; }
}

/// <summary>
/// Decides where a recording is written before it's moved to its output directory.
/// </summary>
internal static class RecordingStagingDirectory
{
    /// <summary>
    /// Gets a new path to write a recording to before it's moved to <paramref name="outputPath"/>.
    /// </summary>
    /// <remarks>
    /// Moving is only atomic, and on Unix only possible for a directory, within one volume, so the staging directory
    /// must be on the volume of the output rather than in the system temp directory. That is beside an output directory
    /// that doesn't exist yet. One that exists can be a mount point, whose parent is on another volume and may not be
    /// writable, so then it's inside it. The name is random so that it never collides with a user's directory or another
    /// recorder's staging directory.
    /// </remarks>
    public static string GetPath(string outputPath)
    {
        var name = $"{Path.GetFileName(outputPath)}.{Path.GetRandomFileName()}.tmp";
        return Path.Combine(Directory.Exists(outputPath) ? outputPath : Path.GetDirectoryName(outputPath) ?? outputPath, name);
    }
}

/// <summary>
/// Reads and writes recording state files.
/// </summary>
internal static class RecordingStateFile
{
    private const int MaxReplaceAttempts = 10;
    private static readonly TimeSpan s_replaceRetryDelay = TimeSpan.FromMilliseconds(50);

    public static void Write(string path, RecordingState state)
    {
        // Write to a sibling file and rename it over the target, so a reader polling the file never sees a partial
        // document. A rename within the same directory is atomic on Windows and Unix.
        var temporaryPath = $"{path}.tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state, RecordingJsonSerializerContext.Default.RecordingState));

        // On Windows, replacing a file fails with a sharing violation while another process has it open without delete
        // sharing. TryRead allows it, but a reader from another tool (or an antivirus scan) may not, and losing the
        // final status would make `aspire otel record stop` report a saved recording as lost. Retry briefly.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporaryPath, path, overwrite: true);
                return;
            }
            // Windows reports a replace blocked by an open handle as either exception, depending on how it was opened.
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MaxReplaceAttempts)
            {
                Thread.Sleep(s_replaceRetryDelay);
            }
        }
    }

    public static RecordingState? TryRead(string path)
    {
        try
        {
            // Share delete (and write) access so a writer can replace the file while it's being read. Without it,
            // Windows refuses the writer's File.Move for as long as this read holds the file open.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(stream, RecordingJsonSerializerContext.Default.RecordingState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The file doesn't exist yet, was removed, or is from an incompatible version.
            return null;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RecordingState))]
[JsonSerializable(typeof(RecordingManifest))]
internal sealed partial class RecordingJsonSerializerContext : JsonSerializerContext;
