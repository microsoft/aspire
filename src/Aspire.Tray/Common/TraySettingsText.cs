// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;

namespace Aspire.Tray;

/// <summary>
/// The user-facing text of the panel's Settings view.
/// </summary>
internal static class TraySettingsText
{
    internal const string StartupDescription = "Keep Aspire available in the notification area.";
    internal const string PanelTitle = "Settings";
    internal const string PanelStartupOption = "Launch at sign-in";
    internal const string StableNativeInstallationRequired = "Run the CLI install script and restart the tray.";

    internal static string GetAboutDescription(bool preview)
        => preview ? "Preview: fake AppHosts and startup settings only." : "Currently in preview.";

    internal static string GetVersionText()
    {
        var assembly = typeof(TraySettingsText).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Development";
        var build = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
            ?? assembly.GetName().Version?.ToString() ?? "Development";
        return string.Join(Environment.NewLine, $"Version: {version}", $"Build: {build}");
    }

    internal static string GetStartupStatus(TrayStartupState state, string? error)
        => Join(error,
            error is null ? null : state.Enabled ? "Launch at sign-in is on." : "Launch at sign-in is off.",
            state.CanEnable ? null : GetStartupRequirement(state));

    internal static string GetStartupRequirement(TrayStartupState state)
        => state.UnavailableReason is null or TrayStartupEntry.Unavailable
            ? StableNativeInstallationRequired
            : state.UnavailableReason;

    internal static string GetReadError(Exception exception, string? writeError)
        => Join(writeError, $"Could not read launch at sign-in: {exception.Message}", "Close and reopen Settings to retry.");

    internal static string GetWriteError(Exception exception)
        => $"Could not change launch at sign-in: {exception.Message}";

    private static string Join(params string?[] messages)
        => string.Join(Environment.NewLine, messages.Where(message => !string.IsNullOrWhiteSpace(message)));
}
