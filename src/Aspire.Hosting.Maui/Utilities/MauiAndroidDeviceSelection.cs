// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Maui.Utilities;

/// <summary>
/// Reads the adb device switches in an Android resource's <c>AdbTarget</c>.
/// </summary>
internal static class MauiAndroidDeviceSelection
{
    /// <summary>
    /// Gets the serial from an <c>-s &lt;serial&gt;</c> target, or <see langword="null"/> for other targets.
    /// </summary>
    public static string? GetSerial(string adbTarget)
    {
        var parts = adbTarget.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts is ["-s", var serial] ? serial : null;
    }

    /// <summary>
    /// Gets whether the target is <c>-d</c>, which adb resolves to the only USB device attached.
    /// </summary>
    public static bool IsOnlyUsbDevice(string adbTarget) => adbTarget.Trim() is "-d";
}
