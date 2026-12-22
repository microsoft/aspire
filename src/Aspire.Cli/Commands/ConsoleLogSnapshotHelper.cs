// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using Aspire.Shared.ConsoleLogs;

namespace Aspire.Cli.Commands;

internal static class ConsoleLogSnapshotHelper
{
    internal static LogEntry ToLogEntry(LogLineJson log)
    {
        // Console snapshots carry timestamps separately, e.g. 2026-10-12T04:13:14.628123456Z.
        // Preserve the original string in JSON; table/MCP display uses DateTime's tick precision.
        DateTime? timestamp = log.Timestamp is not null &&
            DateTime.TryParse(log.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed : null;
        return LogEntry.Create(timestamp, log.Content, log.Content, log.IsError, log.ResourceName);
    }

    internal static async Task<LogsOutput> QueryAsync(
        HttpClient client, string baseUrl, string? resourceName, string? search,
        int? limit, bool includeHidden, bool fromStart, CancellationToken cancellationToken)
    {
        var parameters = new List<string>();
        if (resourceName is not null)
        {
            parameters.Add("resource=" + Uri.EscapeDataString(resourceName));
        }
        if (search is not null)
        {
            parameters.Add("search=" + Uri.EscapeDataString(search));
        }
        if (limit is not null)
        {
            parameters.Add("limit=" + limit.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (includeHidden)
        {
            parameters.Add("includeHidden=true");
        }
        if (fromStart)
        {
            parameters.Add("fromStart=true");
        }
        var url = $"{baseUrl.TrimEnd('/')}/api/telemetry/console-logs" +
            (parameters.Count == 0 ? string.Empty : "?" + string.Join("&", parameters));
        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken).ConfigureAwait(false);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: false, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(LogsCommandJsonContext.Ndjson.LogsOutput, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("Invalid console-log snapshot.");
    }
}
