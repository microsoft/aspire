// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;

namespace Aspire.Dashboard.Model.Otlp;

/// <summary>
/// Parses the values of numeric and date filters. The repository and the telemetry API's search validation both use
/// these methods, so a search value the API accepts is always one the repository can filter on.
/// </summary>
internal static class TelemetryFilterValues
{
    /// <summary>
    /// Parses a duration in milliseconds, such as <c>100</c> or <c>2.5</c>, using the invariant culture.
    /// </summary>
    public static bool TryParseDurationMilliseconds(string value, out double milliseconds)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out milliseconds) && double.IsFinite(milliseconds);
    }

    /// <summary>
    /// Parses a date or date and time as UTC, such as <c>2026-01-15</c> or <c>2026-01-15T09:30:00Z</c>.
    /// A value without a UTC offset is treated as local time on the dashboard server.
    /// </summary>
    public static bool TryParseTimestamp(string value, out DateTime timestamp)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeLocal, out timestamp);
    }
}
