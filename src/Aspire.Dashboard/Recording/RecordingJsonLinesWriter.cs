// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Otlp.Serialization;
using Aspire.Shared.Recording;

namespace Aspire.Dashboard.Recording;

/// <summary>
/// Writes a telemetry store to a recording directory of OTLP JSON Lines files, one file per signal.
/// </summary>
/// <remarks>
/// <para>
/// Each line of <c>traces.jsonl</c>, <c>logs.jsonl</c> and <c>metrics.jsonl</c> is one OTLP export request
/// (<c>{"resourceSpans":[...]}</c>, <c>{"resourceLogs":[...]}</c> or <c>{"resourceMetrics":[...]}</c>) in the OTLP JSON
/// encoding, which is the file exporter format of the OpenTelemetry Collector:
/// <code>
/// {"resourceSpans":[{"resource":{"attributes":[...]},"scopeSpans":[{"scope":{...},"spans":[...]}]}]}
/// {"resourceSpans":[...]}
/// </code>
/// Tools that read OTLP files can query a recording without the dashboard, for example the DuckDB otlp extension
/// (<c>SELECT * FROM read_otlp_traces('recording/traces.jsonl')</c>) or the Collector's otlpjsonfile receiver.
/// Signals are kept in separate files because those readers are documented per signal; how they treat a file that
/// mixes signals isn't documented.
/// See https://opentelemetry.io/docs/specs/otlp/#json-protobuf-encoding and
/// https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/main/exporter/fileexporter/README.md.
/// </para>
/// <para>
/// One difference from the Collector's files: every attribute value is a <c>stringValue</c>, whatever type the app sent
/// (<c>{"stringValue":"500"}</c> rather than <c>{"intValue":"500"}</c>), because the dashboard's store keeps attribute
/// values as text. The command's help and <see cref="RecordingManifest.AttributeValueType"/> say so.
/// </para>
/// <para>
/// <c>recording.json</c> describes the recording (<see cref="RecordingManifest"/>). It isn't OTLP data.
/// </para>
/// </remarks>
internal static class RecordingJsonLinesWriter
{
    private const int FileBufferSize = 64 * 1024;

    public static async Task WriteAsync(SqliteTelemetryRepository repository, string directory, RecordingManifest manifest, Action onPageWritten, CancellationToken cancellationToken)
    {
        var tracesStream = CreateFile(directory, RecordingConstants.TracesFileName);
        await using var _ = tracesStream.ConfigureAwait(false);
        var logsStream = CreateFile(directory, RecordingConstants.LogsFileName);
        await using var __ = logsStream.ConfigureAwait(false);
        var metricsStream = CreateFile(directory, RecordingConstants.MetricsFileName);
        await using var ___ = metricsStream.ConfigureAwait(false);

        await foreach (var page in TelemetryPageReader.ReadAsync(repository, cancellationToken).ConfigureAwait(false))
        {
            var stream = page.Signal switch
            {
                TelemetrySignal.Traces => tracesStream,
                TelemetrySignal.Logs => logsStream,
                TelemetrySignal.Metrics => metricsStream,
                _ => throw new InvalidOperationException($"Unexpected telemetry signal: {page.Signal}")
            };

            // The serializer context writes compact JSON, and a newline-free line is what makes the file JSON Lines.
            // String values that contain newlines are escaped as \n by the serializer, so they can't split a line.
            await JsonSerializer.SerializeAsync(stream, page.Data, OtlpJsonSerializerContext.Default.OtlpTelemetryDataJson, cancellationToken).ConfigureAwait(false);
            stream.WriteByte((byte)'\n');
            onPageWritten();
        }

        var manifestStream = CreateFile(directory, RecordingConstants.ManifestFileName);
        await using var ____ = manifestStream.ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(manifestStream, manifest, RecordingJsonSerializerContext.Default.RecordingManifest, cancellationToken).ConfigureAwait(false);
    }

    private static FileStream CreateFile(string directory, string fileName)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = FileBufferSize,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            // The staging directory is owner-only, but the files can be moved from it into a directory the user created,
            // which others may be able to read. On Windows, files keep the access they inherited where they were created.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(Path.Combine(directory, fileName), options);
    }
}
