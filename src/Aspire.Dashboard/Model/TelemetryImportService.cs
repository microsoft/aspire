// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.Serialization;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Otlp.Serialization;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Service for importing telemetry data from files.
/// </summary>
public sealed class TelemetryImportService
{
    private readonly ITelemetryRepositoryWriter _telemetryRepositoryWriter;
    private readonly IOptionsMonitor<DashboardOptions> _options;
    private readonly ILogger<TelemetryImportService> _logger;
    private readonly ActivitySource _activitySource;

    /// <summary>
    /// Gets a value indicating whether import is enabled.
    /// </summary>
    public bool IsImportEnabled => _options.CurrentValue.UI.DisableImport != true;

    /// <summary>
    /// Initializes a new instance of the <see cref="TelemetryImportService"/> class.
    /// </summary>
    /// <param name="telemetryRepositoryWriter">The telemetry repository writer.</param>
    /// <param name="options">The dashboard options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="activitySource">The dashboard activity source.</param>
    public TelemetryImportService(
        ITelemetryRepositoryWriter telemetryRepositoryWriter,
        IOptionsMonitor<DashboardOptions> options,
        ILogger<TelemetryImportService> logger,
        DashboardActivitySource activitySource)
    {
        _telemetryRepositoryWriter = telemetryRepositoryWriter;
        _options = options;
        _logger = logger;
        _activitySource = activitySource.ActivitySource;
    }

    /// <summary>
    /// Imports telemetry data from a file stream.
    /// </summary>
    /// <param name="fileName">The name of the file being imported.</param>
    /// <param name="stream">The file stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the async operation.</returns>
    /// <exception cref="InvalidOperationException">Thrown when import is disabled.</exception>
    public async Task ImportAsync(string fileName, Stream stream, CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("Import telemetry data", ActivityKind.Internal);

        if (!IsImportEnabled)
        {
            throw new InvalidOperationException("Import is disabled.");
        }

        await ImportCoreAsync(fileName, stream, allowZipFile: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Imports telemetry from disk: a recording directory, an OTLP JSON Lines file, or a dashboard export.
    /// </summary>
    /// <remarks>
    /// Used for the path passed to <c>aspire dashboard run --file</c>, which is imported whether or not import is
    /// enabled in the UI. Unlike <see cref="ImportAsync"/>, which gets a browser upload stream and copies it into
    /// memory, files are read as streams, so large recordings aren't loaded whole.
    /// </remarks>
    internal async Task ImportFileAsync(string path, CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("Import telemetry file", ActivityKind.Internal);

        if (Directory.Exists(path))
        {
            // A recording from `aspire otel record`: traces.jsonl, logs.jsonl and metrics.jsonl, plus a recording.json
            // manifest that isn't telemetry and is skipped by the extension filter.
            foreach (var file in Directory.EnumerateFiles(path, "*.jsonl").Order(StringComparer.Ordinal))
            {
                await ImportFileAsync(file, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // ZipArchive reads synchronously, so open the file for synchronous access.
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var _ = stream.ConfigureAwait(false);
        if (string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            await ImportZipAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ImportCoreAsync(Path.GetFileName(path), stream, allowZipFile: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ImportCoreAsync(string fileName, Stream stream, bool allowZipFile, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        switch (extension)
        {
            case ".zip":
                if (!allowZipFile)
                {
                    // Allowing zip file is a flag to not extract zip files inside zip files. Avoid unexpected recursion.
                    goto default;
                }

                // Copy input stream to MemoryStream because ZipArchive requires synchronous reads and seeking.
                var memoryStream = new MemoryStream();
                await stream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
                memoryStream.Position = 0;

                await ImportZipAsync(memoryStream, cancellationToken).ConfigureAwait(false);
                break;
            case ".json":
                await ImportJsonAsync(fileName, stream, cancellationToken).ConfigureAwait(false);
                break;
            case ".jsonl":
                await ImportJsonLinesAsync(fileName, stream, cancellationToken).ConfigureAwait(false);
                break;
            case ".txt":
                // Text files are console logs - currently ignored as per requirements
                _logger.LogDebug("Ignoring text file {FileName} - console log import not supported", fileName);
                break;
            default:
                _logger.LogDebug("Unsupported file type: {Extension}", extension);
                break;
        }
    }

    private async Task ImportZipAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

        foreach (var entry in archive.Entries)
        {
            using var entryStream = entry.Open();
            await ImportCoreAsync(entry.Name, entryStream, allowZipFile: false, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Imports an OTLP JSON Lines file, such as the files of a recording or of the OpenTelemetry Collector's file
    /// exporter. Each line is one OTLP export request:
    /// <code>
    /// {"resourceSpans":[{"resource":{...},"scopeSpans":[...]}]}
    /// {"resourceLogs":[{"resource":{...},"scopeLogs":[...]}]}
    /// </code>
    /// Blank lines are skipped, and a line that isn't valid OTLP JSON is logged and skipped so one bad line doesn't
    /// lose the rest of the file.
    /// </summary>
    private async Task ImportJsonLinesAsync(string fileName, Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            OtlpTelemetryDataJson? telemetryData;
            try
            {
                telemetryData = JsonSerializer.Deserialize(line, OtlpJsonSerializerContext.DefaultContext.OtlpTelemetryDataJson);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to deserialize line {LineNumber} of {FileName}.", lineNumber, fileName);
                continue;
            }

            if (telemetryData is null)
            {
                continue;
            }

            // Converting to protobuf validates IDs and encoded values, which deserializing doesn't. For example, this
            // line deserializes but its trace ID isn't hex, so the conversion throws:
            //   {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"x","spanId":"0102030405060708"}]}]}]}
            // Skip such a line like an unparsable one. Storage failures aren't caught here, so they still stop the import.
            OtlpTelemetryRequests requests;
            try
            {
                requests = ConvertToProtobuf(telemetryData);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                _logger.LogWarning(ex, "Failed to convert line {LineNumber} of {FileName}.", lineNumber, fileName);
                continue;
            }

            await AddTelemetryAsync($"{fileName}:{lineNumber}", requests).ConfigureAwait(false);
        }
    }

    private async Task ImportJsonAsync(string fileName, Stream stream, CancellationToken cancellationToken)
    {
        // Read the JSON content
        using var reader = new StreamReader(stream);
        var jsonContent = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            _logger.LogWarning("Empty JSON file: {FileName}", fileName);
            return;
        }

        OtlpTelemetryDataJson? telemetryData;
        try
        {
            telemetryData = JsonSerializer.Deserialize(jsonContent, OtlpJsonSerializerContext.DefaultContext.OtlpTelemetryDataJson);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize JSON file: {FileName}", fileName);
            return;
        }

        if (telemetryData is null)
        {
            _logger.LogWarning("Could not deserialize telemetry data from file: {FileName}", fileName);
            return;
        }

        await ImportTelemetryDataAsync(fileName, telemetryData).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the logs, traces and metrics in <paramref name="telemetryData"/> to the current dashboard run.
    /// </summary>
    /// <param name="fileName">The name of the source, for logging.</param>
    /// <param name="telemetryData">The telemetry to import.</param>
    internal Task ImportTelemetryDataAsync(string fileName, OtlpTelemetryDataJson telemetryData) =>
        AddTelemetryAsync(fileName, ConvertToProtobuf(telemetryData));

    /// <summary>
    /// Converts each signal of <paramref name="telemetryData"/> to its OTLP export request.
    /// </summary>
    /// <exception cref="ArgumentException">An ID isn't valid hex of an even length.</exception>
    /// <exception cref="FormatException">An ID or bytes value isn't validly encoded.</exception>
    private static OtlpTelemetryRequests ConvertToProtobuf(OtlpTelemetryDataJson telemetryData) => new(
        telemetryData.ResourceLogs is { Length: > 0 } resourceLogs
            ? OtlpJsonToProtobufConverter.ToProtobuf(new OtlpExportLogsServiceRequestJson { ResourceLogs = resourceLogs })
            : null,
        telemetryData.ResourceSpans is { Length: > 0 } resourceSpans
            ? OtlpJsonToProtobufConverter.ToProtobuf(new OtlpExportTraceServiceRequestJson { ResourceSpans = resourceSpans })
            : null,
        telemetryData.ResourceMetrics is { Length: > 0 } resourceMetrics
            ? OtlpJsonToProtobufConverter.ToProtobuf(new OtlpExportMetricsServiceRequestJson { ResourceMetrics = resourceMetrics })
            : null);

    private async Task AddTelemetryAsync(string fileName, OtlpTelemetryRequests requests)
    {
        var imported = false;

        if (requests.Logs is { } logs)
        {
            var addContext = new AddContext();
            await _telemetryRepositoryWriter.AddLogsAsync(addContext, logs.ResourceLogs).ConfigureAwait(false);
            _logger.LogDebug("Imported logs from {FileName}: {SuccessCount} succeeded, {FailureCount} failed", fileName, addContext.SuccessCount, addContext.FailureCount);
            imported = true;
        }

        if (requests.Traces is { } traces)
        {
            var addContext = new AddContext();
            await _telemetryRepositoryWriter.AddTracesAsync(addContext, traces.ResourceSpans).ConfigureAwait(false);
            _logger.LogDebug("Imported traces from {FileName}: {SuccessCount} succeeded, {FailureCount} failed", fileName, addContext.SuccessCount, addContext.FailureCount);
            imported = true;
        }

        if (requests.Metrics is { } metrics)
        {
            var addContext = new AddContext();
            await _telemetryRepositoryWriter.AddMetricsAsync(addContext, metrics.ResourceMetrics).ConfigureAwait(false);
            _logger.LogDebug("Imported metrics from {FileName}: {SuccessCount} succeeded, {FailureCount} failed", fileName, addContext.SuccessCount, addContext.FailureCount);
            imported = true;
        }

        if (!imported)
        {
            _logger.LogWarning("No telemetry data found in file: {FileName}", fileName);
        }
    }

    private sealed record OtlpTelemetryRequests(
        ExportLogsServiceRequest? Logs,
        ExportTraceServiceRequest? Traces,
        ExportMetricsServiceRequest? Metrics);
}
