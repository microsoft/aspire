// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;

namespace Aspire.Cli.Processes;

/// <summary>
/// Connects a child process to the CLI's command-wide graceful-shutdown window.
/// </summary>
internal static class GracefulShutdownOptionsExtensions
{
    /// <summary>
    /// Returns options whose cancellation ladder signals the process tree within the shared window.
    /// </summary>
    /// <remarks>
    /// When either service is missing, cancellation keeps the force-kill path. Build, restore, and
    /// other non-Run callers intentionally use that path.
    /// </remarks>
    public static T WithGracefulShutdown<T>(this T options, IProcessTreeGracefulShutdownSignaler? signaler, IGracefulShutdownWindow? shutdownWindow)
        where T : ChildProcessOptions
    {
        if (signaler is null || shutdownWindow is null)
        {
            return options;
        }

        // Records clone virtually, so a derived option record keeps its own members.
        return (T)((ChildProcessOptions)options with
        {
            BeginGracefulShutdown = () =>
            {
                if (!shutdownWindow.IsEnabled)
                {
                    return null;
                }
                shutdownWindow.BeginGracefulWindow();
                return shutdownWindow.GracefulShutdownToken;
            },
            RequestGracefulShutdownAsync = (pid, token) => signaler.RequestProcessTreeGracefulShutdownAsync(
                pid, startTime: null, includeStartTimeForDcp: false, token)
        });
    }
}
