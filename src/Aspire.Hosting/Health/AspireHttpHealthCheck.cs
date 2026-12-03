// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Hosting.Health;

/// <summary>
/// Polls an HTTP endpoint and parses the response. Supports the Aspire health check JSON format
/// (written by <c>Aspire.HealthChecks.AspireHealthCheckResponseWriter</c>), which can contain multiple
/// individual health check results that are expanded by <see cref="ResourceHealthCheckService"/>.
/// </summary>
internal static class AspireHttpHealthCheck
{
    /// <summary>
    /// Checks the health of <paramref name="uri"/>. If the response is in the Aspire JSON format, its entries are
    /// returned in the result data for expansion. Otherwise, the HTTP status code is compared with <paramref name="expectedStatusCode"/>.
    /// </summary>
    public static async Task<HealthCheckResult> CheckUriAsync(Uri uri, int expectedStatusCode, Func<HttpClient> httpClientFactory, HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutSource = new CancellationTokenSource(HttpHealthCheckHelpers.DefaultHttpTimeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token, cancellationToken);
            using var response = await httpClientFactory().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, linkedSource.Token).ConfigureAwait(false);

            // Only buffer the body when it is JSON so that probes against arbitrary endpoints (for example, "/" serving HTML)
            // keep the previous headers-only behavior. The body is parsed regardless of the status code because services
            // commonly return 503 for unhealthy dependencies while still describing each individual check.
            if (IsJsonContent(response))
            {
                var content = await response.Content.ReadAsStringAsync(linkedSource.Token).ConfigureAwait(false);
                if (TryParseHealthCheckResponse(content, out var entries, out var parsedStatus, out _))
                {
                    var data = new Dictionary<string, object>
                    {
                        [HealthCheckConstants.DataKeys.MultipleHealthChecks] = true,
                        [HealthCheckConstants.DataKeys.SubEntries] = entries
                    };

                    return new HealthCheckResult(parsedStatus ?? context.Registration.FailureStatus, description: null, data: data);
                }
            }

            return (int)response.StatusCode == expectedStatusCode
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, $"Request to {HttpHealthCheckHelpers.SanitizeUri(uri)} returned {(int)response.StatusCode} {response.StatusCode}");
        }
        catch (Exception ex)
        {
            var friendlyMessage = HttpHealthCheckHelpers.GetFriendlyErrorMessage(uri, ex, cancellationToken);
            return new HealthCheckResult(context.Registration.FailureStatus, friendlyMessage, ex);
        }
    }

    private static bool IsJsonContent(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return mediaType is not null &&
            (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
             mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseHealthCheckResponse(
        string json,
        [NotNullWhen(true)] out Dictionary<string, HealthReportEntry>? entries,
        out HealthStatus? parsedStatus,
        [NotNullWhen(false)] out Exception? exception)
    {
        entries = null;
        parsedStatus = null;
        exception = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty(HealthCheckConstants.JsonProperties.Status, out var statusElement))
            {
                parsedStatus = Enum.Parse<HealthStatus>(statusElement.GetString()!, ignoreCase: true);
            }

            if (!root.TryGetProperty(HealthCheckConstants.JsonProperties.Entries, out var entriesElement))
            {
                exception = new InvalidOperationException("Response does not contain 'entries' property");
                return false;
            }

            entries = [];
            foreach (var entryProperty in entriesElement.EnumerateObject())
            {
                var entryName = entryProperty.Name;
                var entryValue = entryProperty.Value;
                var status = HealthStatus.Unhealthy;
                if (entryValue.TryGetProperty(HealthCheckConstants.JsonProperties.Status, out var entryStatusElement))
                {
                    status = Enum.Parse<HealthStatus>(entryStatusElement.GetString()!, ignoreCase: true);
                }

                var description = entryValue.TryGetProperty(HealthCheckConstants.JsonProperties.Description, out var descElement)
                    ? descElement.GetString()
                    : null;

                var duration = TimeSpan.Zero;
                if (entryValue.TryGetProperty(HealthCheckConstants.JsonProperties.Duration, out var durationElement) &&
                    TimeSpan.TryParse(durationElement.GetString(), out var parsedDuration))
                {
                    duration = parsedDuration;
                }

                Exception? entryException = null;
                if (entryValue.TryGetProperty(HealthCheckConstants.JsonProperties.Exception, out var exceptionElement))
                {
                    var exceptionText = exceptionElement.GetString();
                    if (!string.IsNullOrEmpty(exceptionText))
                    {
                        entryException = new InvalidOperationException(exceptionText);
                    }
                }

                var data = new Dictionary<string, object>();
                if (entryValue.TryGetProperty(HealthCheckConstants.JsonProperties.Data, out var dataElement))
                {
                    foreach (var dataProp in dataElement.EnumerateObject())
                    {
                        data[dataProp.Name] = dataProp.Value.ToString()!;
                    }
                }

                entries[entryName] = new HealthReportEntry(status, description, duration, entryException, data);
            }

            return true;
        }
        catch (Exception ex)
        {
            exception = ex;
            return false;
        }
    }
}
