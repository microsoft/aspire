// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Processes;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Projects;

/// <summary>
/// Optional knobs that govern how a guest process is spawned and torn down. Defaults
/// preserve today's behavior for non-Run callers (publish, scaffolding) — they spawn
/// inheriting the parent console and fall back to force-kill on cancellation. The
/// <c>aspire run</c> path passes a populated record so the launcher uses the same
/// new-console + graceful-then-tree-kill ladder that <c>AppHostServerSession</c> uses
/// for the AppHost server child.
/// </summary>
/// <param name="IsolateConsoleForGracefulShutdown">
/// When <see langword="true"/>, spawn the guest into its own hidden console
/// (<see cref="System.Diagnostics.ProcessStartInfo.CreateNoWindow"/>). Required on Windows so the graceful CTRL+C signal (issued by
/// <see cref="ProcessTreeGracefulShutdownService"/>) can target the guest
/// without also signalling the CLI itself. No-op on Unix where SIGTERM is sufficient.
/// </param>
/// <param name="GracefulShutdownSignaler">
/// The per-OS "ask this process tree to shut down" primitive (DCP <c>stop-process-tree</c>
/// on Windows, SIGTERM via <c>ProcessSignaler</c> on Unix). When non-<see langword="null"/>
/// (and <paramref name="ShutdownService"/> is non-<see langword="null"/>), the launcher's
/// cancellation path issues this signal before escalating to <c>Process.Kill</c>.
/// </param>
/// <param name="ShutdownService">
/// The central graceful-shutdown window. Its <see cref="ConsoleCancellationManager.GracefulShutdownToken"/>
/// bounds both the graceful-signal call and the post-signal wait-for-exit, so a 2nd Ctrl+C
/// (which calls <see cref="ConsoleCancellationManager.Expire"/>)
/// interrupts both immediately and the ladder escalates to <c>Kill(entireProcessTree: true)</c>.
/// </param>
internal sealed record GuestLaunchOptions(
    bool IsolateConsoleForGracefulShutdown = false,
    IProcessTreeGracefulShutdownSignaler? GracefulShutdownSignaler = null,
    IGracefulShutdownWindow? ShutdownService = null)
{
    /// <summary>
    /// Receives a task for the launched process's root exit before the after-launch callback runs.
    /// The task completes when the root process exits, without waiting for redirected output to drain.
    /// Launchers that do not own a local process (for example, the VS Code extension launcher) never invoke it.
    /// </summary>
    public Action<Task<int>>? RootExitStarted { get; init; }
}

/// <summary>
/// Strategy for launching a guest language process.
/// </summary>
internal interface IGuestProcessLauncher
{
    /// <summary>
    /// Launches the guest process with the given command, arguments, and environment.
    /// </summary>
    Task<(int ExitCode, OutputCollector? Output)> LaunchAsync(
        string command,
        string[] args,
        DirectoryInfo workingDirectory,
        IDictionary<string, string> environmentVariables,
        Func<Task>? afterLaunchAsync,
        GuestLaunchOptions? options,
        CancellationToken cancellationToken);
}
