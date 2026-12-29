// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Extensions;

namespace Aspire.Dashboard.Utils;

public enum MillisecondsDisplay
{
    None,
    Truncated,
    Full
}

public enum TimeFormat
{
    System,
    TwelveHour,
    TwentyFourHour
}

public interface ITimeFormatProvider
{
    TimeFormat ResolvedTimeFormat { get; }
}

internal static class FormatHelpers
{
    // Limit size of very long data that is written in large grids.
    public const int ColumnMaximumTextLength = 250;
    public const int TooltipMaximumTextLength = 1500;
    public const string Ellipsis = "…";

    /// <summary>
    /// Formats a DateTime as a local time string (HH:mm:ss.fff) for console output.
    /// </summary>
    public static string FormatConsoleTime(TimeProvider timeProvider, DateTime value)
    {
        return timeProvider.ToLocal(value)
            .ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    public static string FormatTime(TimeProvider timeProvider, DateTime value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null)
    {
        cultureInfo ??= CultureInfo.CurrentCulture;
        var local = timeProvider.ToLocal(value);
        var timeFormat = GetResolvedTimeFormat(timeProvider);
        var pattern = DateFormatStringsHelpers.GetLongTimePattern(cultureInfo, timeFormat, millisecondsDisplay);

        return local.ToString(pattern, cultureInfo);
    }

    public static string FormatTime(TimeProvider timeProvider, DateTimeOffset value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null) =>
        FormatTime(timeProvider, value.UtcDateTime, millisecondsDisplay, cultureInfo);

    public static string FormatDateTime(TimeProvider timeProvider, DateTime value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null)
    {
        cultureInfo ??= CultureInfo.CurrentCulture;
        var local = timeProvider.ToLocal(value);
        var timeFormat = GetResolvedTimeFormat(timeProvider);
        var pattern = DateFormatStringsHelpers.GetShortDateLongTimePattern(cultureInfo, timeFormat, millisecondsDisplay);

        return local.ToString(pattern, cultureInfo);
    }

    public static string FormatDateTime(TimeProvider timeProvider, DateTimeOffset value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null) =>
        FormatDateTime(timeProvider, value.UtcDateTime, millisecondsDisplay, cultureInfo);

    public static string FormatUtcDateTime(TimeProvider timeProvider, DateTime value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null)
    {
        cultureInfo ??= CultureInfo.CurrentCulture;
        var timeFormat = GetResolvedTimeFormat(timeProvider);
        var pattern = DateFormatStringsHelpers.GetShortDateLongTimePattern(cultureInfo, timeFormat, millisecondsDisplay);
        return $"{value.ToUniversalTime().ToString(pattern, cultureInfo)} UTC";
    }

    /// <summary>
    /// Formats a relative-time tooltip with seconds and a date when the time is not today.
    /// </summary>
    public static string FormatTooltipDateTime(TimeProvider timeProvider, DateTime value, CultureInfo? cultureInfo = null) =>
        FormatTimeWithOptionalDate(timeProvider, value, cultureInfo: cultureInfo);

    public static string FormatTooltipDateTime(TimeProvider timeProvider, DateTimeOffset value, CultureInfo? cultureInfo = null) =>
        FormatTooltipDateTime(timeProvider, value.UtcDateTime, cultureInfo);

    private static TimeFormat GetResolvedTimeFormat(TimeProvider timeProvider)
    {
        if (timeProvider is ITimeFormatProvider tfp)
        {
            return tfp.ResolvedTimeFormat;
        }

        return TimeFormat.System;
    }

    public static string FormatTimeWithOptionalDate(TimeProvider timeProvider, DateTime value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null)
    {
        var local = timeProvider.ToLocal(value);

        // If the date is today then only return time, otherwise return entire date time text.
        if (local.Date == timeProvider.GetLocalNow().Date)
        {
            // e.g. "08:57:44" (based on user's culture and preferences)
            // Don't include milliseconds as resource server returned time stamp is second precision.
            return FormatTime(timeProvider, value, millisecondsDisplay, cultureInfo);
        }
        else
        {
            // e.g. "9/02/2024 08:57:44" (based on user's culture and preferences)
            return FormatDateTime(timeProvider, value, millisecondsDisplay, cultureInfo);
        }
    }

    public static string FormatTimeWithOptionalDate(TimeProvider timeProvider, DateTimeOffset value, MillisecondsDisplay millisecondsDisplay = MillisecondsDisplay.None, CultureInfo? cultureInfo = null) =>
        FormatTimeWithOptionalDate(timeProvider, value.UtcDateTime, millisecondsDisplay, cultureInfo);

    public static string FormatNumberWithOptionalDecimalPlaces(double value, int maxDecimalPlaces, CultureInfo? provider = null)
    {
        var formatString = maxDecimalPlaces switch
        {
            1 => "##,0.#",
            2 => "##,0.##",
            3 => "##,0.###",
            4 => "##,0.####",
            5 => "##,0.#####",
            6 => "##,0.######",
            _ => throw new ArgumentException("Unexpected value.", nameof(maxDecimalPlaces))
        };
        return value.ToString(formatString, provider ?? CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Formats a number with fewer decimal places the larger it is, for example 133,472 and 1.335 with four digits.
    /// Digits before the decimal point are never rounded away.
    /// </summary>
    public static string FormatNumberWithSignificantDigits(double value, int significantDigits, CultureInfo? provider = null)
    {
        return RoundToSignificantDigits(value, significantDigits).ToString("##,0.###############", provider ?? CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Rounds the decimal places of a number so that it has about <paramref name="significantDigits"/> digits.
    /// Digits before the decimal point are never rounded away.
    /// </summary>
    public static double RoundToSignificantDigits(double value, int significantDigits)
    {
        if (value == 0)
        {
            return 0;
        }

        if (!double.IsFinite(value))
        {
            return value;
        }

        // Math.Round supports up to 15 decimal places.
        var decimalPlaces = Math.Clamp(significantDigits - 1 - (int)Math.Floor(Math.Log10(Math.Abs(value))), 0, 15);
        // Adding zero changes negative zero, which would be displayed as "-0", to zero.
        return Math.Round(value, decimalPlaces, MidpointRounding.AwayFromZero) + 0.0;
    }

    /// <summary>
    /// Truncates text to at most <paramref name="maxLength"/> UTF-16 code units, including the ellipsis,
    /// without splitting surrogate pairs.
    /// </summary>
    public static string TruncateText(string? text, int maxLength) => TruncateText(text, maxLength, Ellipsis);

    /// <summary>
    /// Truncates text to at most <paramref name="maxLength"/> UTF-16 code units, including
    /// <paramref name="ellipsis"/>, without splitting surrogate pairs.
    /// </summary>
    public static string TruncateText(string? text, int maxLength, string ellipsis)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        var retainedLength = maxLength - ellipsis.Length;
        if (retainedLength > 0 && char.IsHighSurrogate(text[retainedLength - 1]) && char.IsLowSurrogate(text[retainedLength]))
        {
            retainedLength--;
        }

        return string.Concat(text.AsSpan(0, retainedLength), ellipsis);
    }

    public static string CombineWithSeparator(string separator, params string?[] parts)
    {
        return string.Join(separator, parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    public static string FormatFileSize(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MB",
            _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB"
        };
    }
}
