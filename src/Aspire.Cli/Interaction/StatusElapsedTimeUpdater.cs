// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Shared;

namespace Aspire.Cli.Interaction;

/// <summary>
/// Keeps a spinner's status text up to date with how long the current status has been shown, once
/// that passes 5 seconds. For example, <c>Installing npm packages... (12s)</c>.
/// </summary>
/// <remarks>
/// A slow step such as a package restore otherwise shows the same text for a long time, which is hard
/// to tell apart from a hang. The time is per status: it restarts whenever the text changes, so it
/// measures the current step rather than the whole operation.
/// </remarks>
internal sealed class StatusElapsedTimeUpdater : IDisposable
{
    private static readonly TimeSpan s_threshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_refreshInterval = TimeSpan.FromSeconds(1);

    private readonly Action<string> _setStatus;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _timer;
    private readonly Lock _lock = new();
    private string _displayText;
    private long _startTimestamp;
    private bool _disposed;

    /// <param name="setStatus">Sets the spinner's status. The text is Spectre.Console markup.</param>
    /// <param name="displayText">The initial status, as Spectre.Console markup.</param>
    /// <param name="timeProvider">Measures elapsed time and drives refreshes.</param>
    public StatusElapsedTimeUpdater(Action<string> setStatus, string displayText, TimeProvider timeProvider)
    {
        _setStatus = setStatus;
        _displayText = displayText;
        _timeProvider = timeProvider;
        _startTimestamp = timeProvider.GetTimestamp();
        _timer = timeProvider.CreateTimer(_ => Refresh(), state: null, s_refreshInterval, s_refreshInterval);
    }

    public StatusElapsedTimeUpdater(Spectre.Console.StatusContext context, string displayText, TimeProvider timeProvider)
        : this(text => context.Status = text, displayText, timeProvider)
    {
    }

    /// <summary>
    /// Shows a new status. The elapsed time restarts only when the text differs from the current status.
    /// </summary>
    public void SetText(string displayText)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (displayText != _displayText)
            {
                _displayText = displayText;
                _startTimestamp = _timeProvider.GetTimestamp();
            }

            _setStatus(FormatStatus());
        }
    }

    private void Refresh()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _setStatus(FormatStatus());
        }
    }

    private string FormatStatus()
    {
        // Whole seconds, so the text changes once per refresh rather than showing jittery fractions.
        var elapsed = TimeSpan.FromSeconds(Math.Floor(_timeProvider.GetElapsedTime(_startTimestamp).TotalSeconds));
        if (elapsed <= s_threshold)
        {
            return _displayText;
        }

        return $"{_displayText} [dim]({DurationFormatter.FormatDuration(elapsed, CultureInfo.InvariantCulture)})[/]";
    }

    public void Dispose()
    {
        // Mark disposed under the lock so a refresh already queued by the timer can't update the
        // status after the caller's spinner has finished.
        lock (_lock)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }
}
