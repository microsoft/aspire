// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Aspire.Dashboard.Otlp.Model;

/// <summary>
/// Validates the structured log search text accepted by the Dashboard telemetry API, <c>aspire otel logs --search</c>
/// and the MCP <c>list_structured_logs</c> tool, so all of them accept and reject the same searches.
/// </summary>
internal static class TelemetryLogSearch
{
    // Logs without a severity are stored as None, so "severity:None" finds them.
    private static readonly string[] s_searchableSeverityNames = [.. TelemetryLogSeverity.Names, nameof(LogLevel.None)];

    /// <summary>
    /// Returns whether <paramref name="key"/> (lowercase) is a structured log field qualifier.
    /// </summary>
    /// <remarks>
    /// Every caller must parse with the same keys because they decide how text is split. For example,
    /// <c>message:"a severity:b"</c> is a single qualifier only when <c>message</c> is known. Otherwise
    /// <c>severity:b"</c> is parsed as a severity qualifier.
    /// </remarks>
    public static bool IsKnownKey(string key) =>
        IsSeverityKey(key) ||
        key is "resource" or "scope" or "category" or "message" or "msg" or "trace-id" or "traceid" or "span-id" or "spanid" or "event" or "timestamp";

    /// <summary>
    /// Returns whether <paramref name="qualifier"/> targets the log severity, and not an attribute such as <c>@severity:value</c>.
    /// </summary>
    public static bool IsSeverityQualifier(SearchQualifier qualifier) => !qualifier.IsAttribute && IsSeverityKey(qualifier.Key);

    /// <summary>
    /// Finds the first <c>severity:</c> or <c>level:</c> qualifier, negated or not, whose value can't be a severity.
    /// </summary>
    /// <remarks>
    /// Such a value must be rejected because the result would be misleading: <c>severity:Warnng</c> matches no logs and
    /// <c>-severity:Warnng</c> matches every log.
    /// </remarks>
    /// <param name="search">The search text.</param>
    /// <param name="invalidValue">The qualifier value that isn't valid when the method returns <see langword="true"/>.</param>
    public static bool TryGetInvalidSeverity(string? search, [NotNullWhen(true)] out string? invalidValue)
    {
        var parsedSearch = SearchTextParser.ParseSearch(search, IsKnownKey);

        foreach (var qualifier in parsedSearch.Qualifiers.Concat(parsedSearch.NegatedQualifiers))
        {
            if (IsSeverityQualifier(qualifier) && !IsValidSeverity(qualifier))
            {
                invalidValue = qualifier.Value;
                return true;
            }
        }

        invalidValue = null;
        return false;
    }

    private static bool IsValidSeverity(SearchQualifier qualifier)
    {
        // A plain qualifier is a substring match on the severity name, so "severity:warn" is valid.
        // A comparison needs a single level, so only full names are valid in "severity:>=Warning".
        return qualifier.Operator == ComparisonOperator.Contains
            ? s_searchableSeverityNames.Any(name => name.Contains(qualifier.Value, StringComparison.OrdinalIgnoreCase))
            : TelemetryLogSeverity.TryParse(qualifier.Value, out _);
    }

    private static bool IsSeverityKey(string key) => key is "severity" or "level";
}
