// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Dashboard.Api;

/// <summary>
/// Converts telemetry API search text into repository filters, and rejects filters that can't match anything.
/// </summary>
/// <remarks>
/// <para>
/// The search syntax is described on <see cref="SearchTextParser"/>. For example, <c>severity:&gt;=Warning "timed out"</c>
/// becomes a severity filter and the text fragment <c>timed out</c>.
/// </para>
/// <para>
/// The checks are here rather than in the repository because the repository also runs the Dashboard UI's filters,
/// which can come from a page URL. There, a value that can't match is treated as matching nothing instead of failing
/// the page. The API reports the problem so that callers, including the CLI and MCP tools, don't mistake a typo for
/// an empty result.
/// </para>
/// </remarks>
internal static class TelemetrySearchFilters
{
    // Logs without a severity are stored as None, so "severity:None" finds them.
    private static readonly string[] s_searchableSeverityNames = [.. TelemetryLogSeverity.Names, nameof(LogLevel.None)];
    private static readonly string[] s_spanStatusNames = Enum.GetNames<OtlpSpanStatusCode>();
    private static readonly string[] s_spanKindNames = Enum.GetNames<OtlpSpanKind>();

    /// <summary>
    /// Adds the filters of a structured log search to <paramref name="filters"/>, and returns its text fragments.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException">A filter in <paramref name="search"/> can't match anything.</exception>
    public static string[]? AddLogFilters(string? search, List<TelemetryFilter> filters) =>
        AddFilters(search, filters, TelemetrySignal.Logs);

    /// <summary>
    /// Adds the filters of a span or trace search to <paramref name="filters"/>, and returns its text fragments.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException">A filter in <paramref name="search"/> can't match anything.</exception>
    public static string[]? AddSpanFilters(string? search, List<TelemetryFilter> filters) =>
        AddFilters(search, filters, TelemetrySignal.Spans);

    private static string[]? AddFilters(string? search, List<TelemetryFilter> filters, TelemetrySignal signal)
    {
        Func<string, string?> resolveKey = signal == TelemetrySignal.Logs ? ResolveLogFieldKey : ResolveSpanFieldKey;

        if (string.IsNullOrEmpty(search))
        {
            return null;
        }

        // A key that isn't a known field, such as "http" in "http://localhost", is parsed as text instead of a filter.
        var parsedSearch = SearchTextParser.ParseSearch(search, key => resolveKey(key) is not null);
        if (parsedSearch.IsEmpty)
        {
            return null;
        }

        // The parser keeps "duration:>" as text, which would search for that text instead of comparing anything.
        if (parsedSearch.IncompleteComparisons is [var incompleteComparison, ..])
        {
            var example = signal == TelemetrySignal.Logs ? "severity:>=Warning" : "duration:>100";
            throw new InvalidTelemetrySearchException($"The search filter '{incompleteComparison}' is not valid: a comparison needs a value after the operator, for example {example}.");
        }

        foreach (var qualifier in parsedSearch.Qualifiers)
        {
            filters.Add(CreateFilter(qualifier, negated: false, signal, resolveKey));
        }

        foreach (var qualifier in parsedSearch.NegatedQualifiers)
        {
            filters.Add(CreateFilter(qualifier, negated: true, signal, resolveKey));
        }

        return parsedSearch.TextFragments;
    }

    private static FieldTelemetryFilter CreateFilter(SearchQualifier qualifier, bool negated, TelemetrySignal signal, Func<string, string?> resolveKey)
    {
        // Attributes are matched by name. A known key always resolves, because the parser only creates qualifiers for those.
        var field = qualifier.IsAttribute ? qualifier.Key : resolveKey(qualifier.Key)!;
        var isComparison = qualifier.Operator != ComparisonOperator.Contains;
        var comparableKeys = signal == TelemetrySignal.Logs ? "severity and timestamp" : "duration and timestamp";

        // A field is checked only for the signal whose repository reads it as that field. The other signal stores no such
        // field, so it matches the name as an ordinary attribute: "@trace.status:Okay" in a log search is a text match.
        switch (signal, field)
        {
            case (TelemetrySignal.Logs, KnownStructuredLogFields.LevelField):
                if (isComparison)
                {
                    // The level name is compared as text, so a comparison uses the numeric severity instead.
                    // It needs a whole name: "warn" in "severity:>=warn" could mean more than one level.
                    if (!TelemetryLogSeverity.TryParse(qualifier.Value, out _))
                    {
                        throw Invalid(qualifier, negated, $"comparisons need a full severity name. Valid values are: {string.Join(", ", TelemetryLogSeverity.Names)}.");
                    }

                    field = nameof(OtlpLogEntry.Severity);
                }
                else
                {
                    EnsurePartOfName(qualifier, negated, s_searchableSeverityNames, "severity", TelemetryLogSeverity.Names);
                }
                break;

            case (TelemetrySignal.Spans, KnownTraceFields.StatusField):
                EnsureNotComparison(qualifier, negated, isComparison, comparableKeys);
                EnsurePartOfName(qualifier, negated, s_spanStatusNames, "status", s_spanStatusNames);
                break;

            case (TelemetrySignal.Spans, KnownTraceFields.KindField):
                EnsureNotComparison(qualifier, negated, isComparison, comparableKeys);
                EnsurePartOfName(qualifier, negated, s_spanKindNames, "kind", s_spanKindNames);
                break;

            case (TelemetrySignal.Spans, KnownTraceFields.DurationField):
                if (!isComparison)
                {
                    throw Invalid(qualifier, negated, "duration needs a comparison operator (>, >=, < or <=), for example duration:>100.");
                }
                if (!TelemetryFilterValues.TryParseDurationMilliseconds(qualifier.Value, out _))
                {
                    throw Invalid(qualifier, negated, $"'{qualifier.Value}' isn't a number of milliseconds, for example duration:>100.");
                }
                break;

            case (TelemetrySignal.Spans, KnownTraceFields.TimestampField):
            case (TelemetrySignal.Logs, KnownStructuredLogFields.TimestampField):
                if (!isComparison)
                {
                    throw Invalid(qualifier, negated, "timestamp needs a comparison operator (>, >=, < or <=), for example timestamp:>=2026-01-15.");
                }
                if (!TelemetryFilterValues.TryParseTimestamp(qualifier.Value, out _))
                {
                    throw Invalid(qualifier, negated, $"'{qualifier.Value}' isn't a date or a date and time, for example timestamp:>=2026-01-15T09:30:00Z.");
                }
                break;

            default:
                // Other fields and attributes are compared as text, where >, >=, < and <= never match.
                EnsureNotComparison(qualifier, negated, isComparison, comparableKeys);
                break;
        }

        return new FieldTelemetryFilter
        {
            Field = field,
            Value = qualifier.Value,
            Condition = ToFilterCondition(qualifier.Operator, negated)
        };
    }

    private static void EnsureNotComparison(SearchQualifier qualifier, bool negated, bool isComparison, string comparableKeys)
    {
        if (isComparison)
        {
            throw Invalid(qualifier, negated, $"comparison operators are only supported for {comparableKeys}.");
        }
    }

    // A plain filter matches when the stored name contains the value, so "severity:warn" finds Warning logs.
    // A value that isn't part of any name can never match, and is most likely a typo.
    private static void EnsurePartOfName(SearchQualifier qualifier, bool negated, string[] names, string fieldName, IEnumerable<string> displayedNames)
    {
        if (!names.Any(name => name.Contains(qualifier.Value, StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid(qualifier, negated, $"'{qualifier.Value}' doesn't match any {fieldName}. Valid values are: {string.Join(", ", displayedNames)}.");
        }
    }

    private static InvalidTelemetrySearchException Invalid(SearchQualifier qualifier, bool negated, string reason)
    {
        var op = qualifier.Operator switch
        {
            ComparisonOperator.GreaterThan => ">",
            ComparisonOperator.GreaterThanOrEqual => ">=",
            ComparisonOperator.LessThan => "<",
            ComparisonOperator.LessThanOrEqual => "<=",
            _ => string.Empty
        };
        var text = $"{(negated ? "-" : string.Empty)}{(qualifier.IsAttribute ? "@" : string.Empty)}{qualifier.Key}:{op}{qualifier.Value}";

        return new InvalidTelemetrySearchException($"The search filter '{text}' is not valid: {reason}");
    }

    /// <summary>
    /// Maps user-facing log qualifier key names to internal field constants used by
    /// <see cref="OtlpLogEntry.GetFieldValue"/>. Returns null for unrecognized keys.
    /// </summary>
    private static string? ResolveLogFieldKey(string key) => key switch
    {
        "severity" or "level" => KnownStructuredLogFields.LevelField,
        "resource" => KnownResourceFields.ServiceNameField,
        "scope" or "category" => KnownStructuredLogFields.CategoryField,
        "message" or "msg" => KnownStructuredLogFields.MessageField,
        "trace-id" or "traceid" => KnownStructuredLogFields.TraceIdField,
        "span-id" or "spanid" => KnownStructuredLogFields.SpanIdField,
        "event" => KnownStructuredLogFields.EventNameField,
        "timestamp" => KnownStructuredLogFields.TimestampField,
        _ => null
    };

    /// <summary>
    /// Maps user-facing span qualifier key names to internal field constants used by
    /// <see cref="OtlpSpan.GetFieldValue"/>. Returns null for unrecognized keys.
    /// </summary>
    private static string? ResolveSpanFieldKey(string key) => key switch
    {
        "name" => KnownTraceFields.NameField,
        "resource" => KnownResourceFields.ServiceNameField,
        "scope" or "source" => KnownSourceFields.NameField,
        "status" => KnownTraceFields.StatusField,
        "kind" => KnownTraceFields.KindField,
        "trace-id" or "traceid" => KnownTraceFields.TraceIdField,
        "span-id" or "spanid" => KnownTraceFields.SpanIdField,
        "duration" => KnownTraceFields.DurationField,
        "timestamp" => KnownTraceFields.TimestampField,
        _ => null
    };

    /// <summary>
    /// Maps a <see cref="ComparisonOperator"/> to the corresponding <see cref="FilterCondition"/>,
    /// inverting the logic when the qualifier is negated.
    /// </summary>
    private static FilterCondition ToFilterCondition(ComparisonOperator op, bool negated) => (op, negated) switch
    {
        (ComparisonOperator.Contains, false) => FilterCondition.Contains,
        (ComparisonOperator.Contains, true) => FilterCondition.NotContains,
        (ComparisonOperator.GreaterThan, false) => FilterCondition.GreaterThan,
        (ComparisonOperator.GreaterThan, true) => FilterCondition.LessThanOrEqual,
        (ComparisonOperator.GreaterThanOrEqual, false) => FilterCondition.GreaterThanOrEqual,
        (ComparisonOperator.GreaterThanOrEqual, true) => FilterCondition.LessThan,
        (ComparisonOperator.LessThan, false) => FilterCondition.LessThan,
        (ComparisonOperator.LessThan, true) => FilterCondition.GreaterThanOrEqual,
        (ComparisonOperator.LessThanOrEqual, false) => FilterCondition.LessThanOrEqual,
        (ComparisonOperator.LessThanOrEqual, true) => FilterCondition.GreaterThan,
        _ => FilterCondition.Contains
    };

    private enum TelemetrySignal
    {
        Logs,
        Spans
    }
}
