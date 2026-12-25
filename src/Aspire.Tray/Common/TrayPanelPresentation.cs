// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray;

/// <summary>Formats AppHost status for the shared flyout and native menus.</summary>
internal static class TrayPanelPresentation
{
    internal static PanelStatusGlyph GetStatusGlyph(AppHostMenuItem host, bool live) => host switch
    {
        { IsStarting: true } or { IsStopping: true } => PanelStatusGlyph.Busy,
        { IsRunning: false } => host.Error is null ? PanelStatusGlyph.Stopped : PanelStatusGlyph.Warning,
        _ when !live => PanelStatusGlyph.Unknown,
        { Error: not null } => PanelStatusGlyph.Warning,
        { Health: AppHostHealth.Healthy } => PanelStatusGlyph.Healthy,
        { Health: AppHostHealth.Warning } => PanelStatusGlyph.Warning,
        { Health: AppHostHealth.Unhealthy } => PanelStatusGlyph.Unhealthy,
        _ => PanelStatusGlyph.Unknown
    };

    /// <summary>
    /// Returns the second line of a row: <c>{short status} · {parent/dir}</c>, with the PID only when
    /// the row needs it to be told apart. The path range marks the only part the renderer
    /// may shorten. Errors replace the whole line.
    /// </summary>
    internal static (string Text, Range? PathRange) GetRowDetail(AppHostMenuItem host, bool live, bool showPid, bool nested)
    {
        if (host.Error is { } error)
        {
            return (error, null);
        }
        var status = host switch
        {
            { IsStarting: true } => "Starting…",
            { IsStopping: true } => "Stopping…",
            // Offline rows carry the controller's source-file probe ("AppHost source file not found").
            { IsRunning: false } when host.Id.AppHostPid == 0 && host.Subtitle != "Stopped" => host.Subtitle,
            { IsRunning: false } => "Stopped",
            _ when !live => "Status unavailable",
            { Health: AppHostHealth.Warning } => "Needs attention",
            { Health: AppHostHealth.Unhealthy } => "Unhealthy",
            { Health: AppHostHealth.NoResources } => "No resources",
            _ => "Running"
        };
        var prefix = $"{status} · ";
        var suffix = showPid ? $" · PID {host.Id.AppHostPid}" : "";
        // Instances in a group share the AppHost's place inside the repository, such as
        // src/Shop.AppHost, so show the checkout instead: that is where they differ.
        var location = AppHostPresentation.GetLocation(nested && host.Checkout is { } checkout
            ? Path.Combine(checkout.Directory, Path.GetFileName(host.Id.AppHostPath)) : host.Id.AppHostPath);
        return ($"{prefix}{location}{suffix}", prefix.Length..(prefix.Length + location.Length));
    }

    /// <summary>Returns the concise header status line and the color of its connection dot.</summary>
    internal static (string Text, PanelColor Dot) GetHeaderStatus(TrayViewState state, TrayPanelPalette palette)
    {
        switch (state.Discovery)
        {
            case DiscoveryState.Connecting:
                return ("Connecting…", palette.Neutral);
            case DiscoveryState.Disconnected:
                return ("Reconnecting…", palette.Warning);
            case DiscoveryState.Incompatible:
                return ("Incompatible CLI", palette.Danger);
            case DiscoveryState.LimitExceeded:
                return ("Discovery limit exceeded", palette.Danger);
        }
        var running = state.AppHosts.Count(host => host.IsRunning && host.Id.AppHostPid != 0);
        var visibleStarting = state.AppHosts.Concat(state.RecentAppHosts).Count(host => host.IsStarting);
        // Pending starts can be hidden while awaiting discovery or overlap visible rows.
        var starting = Math.Max(state.StartingAppHostCount, visibleStarting);
        var attention = state.AppHosts.Concat(state.RecentAppHosts).Count(host => host.Error is not null
            || (host.IsRunning && host.Id.AppHostPid != 0 && host.Health is AppHostHealth.Warning or AppHostHealth.Unhealthy));
        var parts = new List<string>();
        if (running > 0)
        {
            parts.Add($"{running} running");
        }
        if (starting > 0)
        {
            parts.Add($"{starting} starting");
        }
        if (attention > 0)
        {
            parts.Add($"{attention} need{(attention == 1 ? "s" : "")} attention");
        }
        var text = starting > 0 && visibleStarting == 0 && running == 0 && attention == 0
            ? $"Starting {starting} AppHost{(starting == 1 ? "" : "s")}..."
            : parts.Count == 0 ? "No AppHosts running" : string.Join(" · ", parts);
        // The dot reflects the worst AppHost, matching the row glyphs: red for errors or unhealthy
        // AppHosts, amber for ones that need attention or are starting, neutral when nothing is
        // running, and green otherwise.
        var live = state.AppHosts.Concat(state.RecentAppHosts).Where(host => host.IsRunning && host.Id.AppHostPid != 0).ToList();
        var dot = state.AppHosts.Concat(state.RecentAppHosts).Any(host => host.Error is not null)
            || live.Any(host => host.Health is AppHostHealth.Unhealthy) ? palette.Danger
            : starting > 0 || live.Any(host => host.Health is AppHostHealth.Warning) ? palette.Warning
            : parts.Count == 0 ? palette.Neutral
            : palette.Success;
        return (text, dot);
    }
}
