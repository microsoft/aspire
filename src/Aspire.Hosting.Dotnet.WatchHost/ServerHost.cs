// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using static Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Runs the .NET watcher in a contained process tree for the <c>server</c> command, and ends the tree when it is
/// stopped.
/// </summary>
/// <remarks>
/// <para>
/// Usage: <c>dotnet exec Aspire.Hosting.Dotnet.WatchHost.dll server -- &lt;dotnet&gt; exec &lt;watcher.dll&gt; server ...</c>,
/// where <c>&lt;dotnet&gt;</c> is the <c>dotnet</c> executable of the .NET installation that runs the watcher.
/// </para>
/// <para>
/// A stop signal would not make the watcher stop the services it launched (see
/// <see cref="Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol.ServerCommand"/>), so a stop request to this host starts
/// a bounded shutdown instead: the watcher gets a grace period to end the services whose proxies have disconnected,
/// and then its whole process tree is ended.
/// </para>
/// <para>
/// The watcher runs under the shared process supervisor (<see cref="ProcessSupervisor"/>): this assembly re-executed as
/// a guardian that holds the watcher and every process it starts in a new Unix process group or a kill-on-close Windows
/// job object, and ends them when this host exits, even when the host is killed. This host itself stays outside the
/// group or job, so ending the tree cannot end the host before it reports the outcome. On Windows the guardian also
/// runs on a hidden console of its own, so that DCP's stop request, a console control event, reaches only this host,
/// and this host joins a job object of its own that only keeps track of the tree's processes
/// (<see cref="ProcessTreeJob"/>), so it can tell when all of them have exited.
/// </para>
/// </remarks>
internal static class ServerHost
{
    private const string DiagnosticPrefix = "dotnet-watch server";

    // The host's own roll-forward policy: the RollForward property of its project, and the --roll-forward option that
    // Aspire starts it with.
    private const string HostRollForward = "Major";

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Runs the <c>server</c> command.
    /// </summary>
    /// <param name="args">The arguments after the command name.</param>
    /// <param name="getEnvironmentVariable">Reads the host's environment.</param>
    /// <param name="processFactory">Creates the owned process tree that runs the watcher.</param>
    /// <param name="processTreeCounter">
    /// Counts the processes of the watcher's tree, or <see langword="null"/> where disposing the tree already waits until
    /// all of them have exited: on Unix, until the supervisor's process group has no members left.
    /// </param>
    /// <param name="temporaryStorage">Allocates a private directory for the watcher's exit code when no cleanup marker is set.</param>
    /// <param name="output">Receives the watcher's standard output.</param>
    /// <param name="error">Receives the watcher's standard error and the host's diagnostics.</param>
    /// <param name="stopToken">Canceled when the host is asked to stop.</param>
    /// <returns>The watcher's exit code, or an exit code from <see cref="Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol"/>.</returns>
    public static async Task<int> RunAsync(
        string[] args,
        Func<string, string?> getEnvironmentVariable,
        IChildProcessFactory processFactory,
        IProcessTreeCounter? processTreeCounter,
        ITemporaryStorage temporaryStorage,
        TextWriter output,
        TextWriter error,
        CancellationToken stopToken)
    {
        // The watcher's output callbacks and the diagnostics can run on different threads.
        output = TextWriter.Synchronized(output);
        error = TextWriter.Synchronized(error);
        var diagnostics = new DiagnosticWriter(error);
        var cleanupMarker = getEnvironmentVariable(CleanupMarkerVariable);

        // A marker that exists already is an earlier server's report, or someone else's file. A caller that waited for it
        // would take it as this server's confirmation that no process is left, so nothing starts and the file stays.
        if (!string.IsNullOrEmpty(cleanupMarker) && Path.Exists(cleanupMarker))
        {
            diagnostics.Write($"the cleanup marker '{cleanupMarker}' already exists; each server needs a marker that does not exist yet.");
            return UsageExitCode;
        }

        if (args is not [ArgumentSeparator, { Length: > 0 } fileName, .. var arguments])
        {
            diagnostics.Write($"usage: {ServerCommand} {ArgumentSeparator} <executable> [arguments]");

            // No process was started, so none can be left.
            return AcknowledgeCleanup(cleanupMarker, UsageExitCode, diagnostics);
        }

        // On Windows, DCP stops the watch host with a console control event: CTRL+BREAK to the host's process group, or
        // CTRL+C to every process attached to the host's console. A watcher without web projects exits on either (see
        // DotnetWatchHostProtocol.ServerCommand), and the supervisor's kill-on-close job then ends its services at once,
        // before the grace period. CreateNoWindow carries over to the supervisor, so the supervisor, the watcher, and the
        // services get a hidden console of their own that neither event reaches; the watcher still stops each service
        // with a CTRL+C to that service's process group.
        var watcher = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = OperatingSystem.IsWindows() };
        foreach (var argument in arguments)
        {
            watcher.ArgumentList.Add(argument);
        }

        RemovePrivateVariables(watcher.Environment);

        // Before the supervisor starts, so that every process of the watcher's tree is counted.
        try
        {
            processTreeCounter?.StartCounting();
        }
        catch (Exception ex)
        {
            diagnostics.Write($"could not count the processes that it starts: {ex.Message}");

            // No process was started, so none can be left.
            return AcknowledgeCleanup(cleanupMarker, LaunchFailedExitCode, diagnostics);
        }

        // The supervisor reports the watcher's exit code through a file. With a cleanup marker, the file goes next to the
        // marker, in the caller's private run directory, so that a host that is killed before it can delete the file
        // leaves nothing behind outside that directory. Without a marker, it goes in a private temporary directory.
        string completionPath;
        DirectoryInfo? completionDirectory = null;
        try
        {
            if (string.IsNullOrEmpty(cleanupMarker))
            {
                completionDirectory = temporaryStorage.CreateTempSubdirectory("aspire-watch-host-");
                completionPath = Path.Combine(completionDirectory.FullName, "exit-code");
            }
            else
            {
                completionPath = GetCompletionPath(cleanupMarker);

                // A report that an earlier server for the same marker left behind, for example because it was killed,
                // would otherwise be read as this watcher's exit code.
                File.Delete(completionPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            diagnostics.Write($"could not prepare the file for the watcher's exit code: {ex.Message}");
            return AcknowledgeCleanup(cleanupMarker, LaunchFailedExitCode, diagnostics);
        }

        int? exitCode;
        try
        {
            var shutdownGrace = GetShutdownGrace(getEnvironmentVariable(ServerShutdownGraceVariable));
            exitCode = await RunWatcherAsync(watcher, completionPath, shutdownGrace, processFactory, processTreeCounter, output, error, diagnostics, stopToken).ConfigureAwait(false);
        }
        finally
        {
            // Before the marker is written: once it exists, the caller may delete or reuse the run directory.
            DeleteCompletionFile(completionPath, completionDirectory, diagnostics);
        }

        return exitCode is { } code ? AcknowledgeCleanup(cleanupMarker, code, diagnostics) : CleanupFailedExitCode;
    }

    // The file next to the cleanup marker through which the supervisor reports the watcher's exit code. Its name starts
    // with the marker's file name, so servers with different markers can share a directory.
    private static string GetCompletionPath(string cleanupMarker) => Path.GetFullPath(cleanupMarker) + ".exit-code";

    /// <summary>
    /// Gets the grace period from the value of
    /// <see cref="Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol.ServerShutdownGraceVariable"/>, or the default when
    /// the value is missing or not a whole number of milliseconds of zero or more.
    /// </summary>
    internal static TimeSpan GetShutdownGrace(string? value) =>
        TimeSpan.FromMilliseconds(int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds >= 0
            ? milliseconds
            : DefaultServerShutdownGraceMilliseconds);

    /// <summary>
    /// Removes the watch host's private variables from the watcher's environment, which services inherit.
    /// </summary>
    internal static void RemovePrivateVariables(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(IsPrivateVariable).ToList())
        {
            environment.Remove(name);
        }
    }

    // Returns the watcher's exit code or a host exit code once the tree's cleanup is verified, or null when it is not.
    private static async Task<int?> RunWatcherAsync(
        ProcessStartInfo watcher,
        string completionPath,
        TimeSpan shutdownGrace,
        IChildProcessFactory processFactory,
        IProcessTreeCounter? processTreeCounter,
        TextWriter output,
        TextWriter error,
        DiagnosticWriter diagnostics,
        CancellationToken stopToken)
    {
        using var graceWindow = new CancellationTokenSource();
        var options = new ChildProcessOptions
        {
            Lifetime = ChildProcessLifetime.OwnedTree,
            // This host reads the watcher's exit code from its own completion path. When the supervisor reported none
            // (the watcher did not start, or the supervisor failed), ChildProcess returns the supervisor's own exit code
            // instead, which on Unix is the 137 of the SIGKILL the supervisor sends to its process group, or throws when
            // that code is 0. Either way this host reports a launch failure.
            CompletionPath = completionPath,
            CreateSupervisorStartInfo = CreateSupervisorStartInfo,
            BeginGracefulShutdown = () =>
            {
                diagnostics.Write(string.Create(CultureInfo.InvariantCulture,
                    $"stopping the watcher; its process tree ends unless it exits within {(long)shutdownGrace.TotalMilliseconds} ms."));
                graceWindow.CancelAfter(shutdownGrace);
                return graceWindow.Token;
            },
            // A signal would not make the watcher stop its services (see ServerCommand), so none is sent.
            // ChildProcess ends the tree when the grace period is over.
            RequestGracefulShutdownAsync = static (_, _) => Task.CompletedTask,
            StandardOutputCallback = output.WriteLine,
            StandardErrorCallback = error.WriteLine,
            Logger = diagnostics,
        };

        IChildProcess? process = null;
        var stopped = false;
        try
        {
            process = processFactory.Create(watcher, options);
            if (stopToken.IsCancellationRequested)
            {
                stopped = true;
            }
            else
            {
                await process.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await process.WaitForExitAsync(stopToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            stopped = true;
        }
        catch (Exception ex)
        {
            // The watcher could not be started, its supervisor reported no exit code, or ChildProcess could not verify
            // the cleanup of the tree, also after a stop request. Disposal below ends and verifies the tree again.
            stopped = stopToken.IsCancellationRequested;
            diagnostics.Write(ex.Message);
        }

        var disposed = true;
        if (process is not null)
        {
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                diagnostics.Write($"could not verify that the watcher's process tree has exited: {ex.Message}");
                disposed = false;
            }
        }

        // Also after a failed disposal, so that no exit code is returned while a counted process may still be running.
        // The same bound as the tree's own cleanup.
        if (!await WaitForProcessTreeExitAsync(processTreeCounter, options.TerminationTimeout, diagnostics).ConfigureAwait(false) || !disposed)
        {
            return null;
        }

        if (stopped)
        {
            return StoppedExitCode;
        }

        if (ReadExitCode(completionPath) is { } exitCode)
        {
            return exitCode;
        }

        diagnostics.Write("the watcher process did not start or did not report its completion.");
        return LaunchFailedExitCode;
    }

    // Returns whether no counted process of the watcher's tree is left, or true when there is no counter.
    private static async Task<bool> WaitForProcessTreeExitAsync(IProcessTreeCounter? processTreeCounter, TimeSpan timeout, DiagnosticWriter diagnostics)
    {
        if (processTreeCounter is null)
        {
            return true;
        }

        try
        {
            var running = await processTreeCounter.WaitForExitAsync(timeout).ConfigureAwait(false);
            if (running == 0)
            {
                return true;
            }

            diagnostics.Write(string.Create(CultureInfo.InvariantCulture,
                $"could not verify that the watcher's process tree has exited: {running} of its processes still running after {(long)timeout.TotalMilliseconds} ms."));
        }
        catch (Exception ex)
        {
            diagnostics.Write($"could not verify that the watcher's process tree has exited: {ex.Message}");
        }

        return false;
    }

    // ProcessSupervisor.CreateStartInfo builds a new ProcessStartInfo for the supervisor without the caller's encodings,
    // and on Windows .NET then decodes redirected output with the console's code page. The watcher writes UTF-8
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch/UI/PhysicalConsole.cs#L18),
    // so non-ASCII build output and paths would be corrupted on double-byte code pages such as 932 or 936. The watcher
    // inherits the supervisor's output pipes, so the supervisor's start info decides how its output is decoded.
    private static ProcessStartInfo CreateSupervisorStartInfo(ProcessStartInfo watcher, string? completionPath, TimeSpan terminationTimeout)
    {
        var startInfo = ProcessSupervisor.CreateStartInfo(watcher, completionPath, terminationTimeout);
        startInfo.StandardOutputEncoding = s_utf8;
        startInfo.StandardErrorEncoding = s_utf8;
        ApplyHostRollForward(startInfo, typeof(ServerHost).Assembly.Location);
        return startInfo;
    }

    /// <summary>
    /// Rewrites the supervisor command <c>dotnet &lt;host.dll&gt; ...</c>, which
    /// <see cref="ProcessSupervisor.CreateStartInfo(ProcessStartInfo, string, TimeSpan)"/> creates for an app that
    /// <c>dotnet</c> runs, to <c>dotnet exec --roll-forward Major &lt;host.dll&gt; ...</c>, so the supervisor rolls forward
    /// to newer runtimes as this host does. Leaves any other command unchanged.
    /// </summary>
    /// <remarks>
    /// The supervisor re-executes this host with its application arguments only, without the <c>--roll-forward</c> option
    /// that the host was started with. The .NET host lets <c>DOTNET_ROLL_FORWARD</c> override <c>runtimeconfig.json</c>,
    /// and <c>--roll-forward</c> override both
    /// (<see href="https://learn.microsoft.com/dotnet/core/versions/selection#precedence"/>), so without the option a
    /// global <c>DOTNET_ROLL_FORWARD</c> such as <c>Minor</c> would keep the supervisor from starting on a machine without
    /// a .NET 10 runtime. Setting the variable instead would pass it on to the watcher and the services.
    /// </remarks>
    internal static void ApplyHostRollForward(ProcessStartInfo startInfo, string hostAssemblyPath)
    {
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.GetFileNameWithoutExtension(startInfo.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && startInfo.ArgumentList is [var applicationPath, ..]
            && hostAssemblyPath.Length > 0
            && applicationPath.Equals(hostAssemblyPath, pathComparison))
        {
            startInfo.ArgumentList.Insert(0, "exec");
            startInfo.ArgumentList.Insert(1, "--roll-forward");
            startInfo.ArgumentList.Insert(2, HostRollForward);
        }
    }

    private static void DeleteCompletionFile(string completionPath, DirectoryInfo? completionDirectory, DiagnosticWriter diagnostics)
    {
        try
        {
            if (completionDirectory is not null)
            {
                completionDirectory.Delete(recursive: true);
            }
            else
            {
                File.Delete(completionPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Write($"could not delete '{completionDirectory?.FullName ?? completionPath}': {ex.Message}");
        }
    }

    private static int? ReadExitCode(string completionPath)
    {
        try
        {
            // The supervisor writes the watcher's exit code as invariant digits, for example "7" or "-1073741510".
            return int.TryParse(File.ReadAllText(completionPath), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode)
                ? exitCode
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Writes the cleanup marker and returns exitCode, or returns CleanupFailedExitCode when the marker cannot be written,
    // so that an exit code other than CleanupFailedExitCode always comes with the requested marker.
    private static int AcknowledgeCleanup(string? markerPath, int exitCode, DiagnosticWriter diagnostics)
    {
        if (string.IsNullOrEmpty(markerPath))
        {
            return exitCode;
        }

        // Write a temporary file in the marker's directory and rename it, so a reader never sees a partial marker.
        var temporaryPath = $"{markerPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, CleanupMarkerContent);
            File.Move(temporaryPath, markerPath, overwrite: true);
            return exitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            diagnostics.Write($"could not write the cleanup marker '{markerPath}': {ex.Message}");
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception deleteException) when (deleteException is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Best effort: when the write itself failed, the temporary file may not exist.
            }

            return CleanupFailedExitCode;
        }
    }

    /// <summary>
    /// Writes the host's diagnostics, and the supervisor's and <see cref="ChildProcess"/>'s warnings and errors, to
    /// standard error with a <c>dotnet-watch server:</c> prefix.
    /// </summary>
    private sealed class DiagnosticWriter(TextWriter writer) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // The supervisor's informational records (start, clean exit) would only add noise to the watcher's output.
        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                var message = formatter(state, exception);
                Write(exception is null ? message : $"{message} {exception.Message}");
            }
        }

        public void Write(string message)
        {
            try
            {
                writer.WriteLine($"{DiagnosticPrefix}: {message}");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Standard error is gone; the exit code still reports the outcome.
            }
        }
    }
}
