// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Turns the stop requests that DCP or a terminal sends into cancellation instead of process termination.
/// </summary>
internal sealed partial class ShutdownSignal : IDisposable
{
    // On Windows, .NET maps SIGINT to CTRL_C_EVENT, SIGQUIT to CTRL_BREAK_EVENT, SIGTERM to CTRL_SHUTDOWN_EVENT, and
    // SIGHUP to CTRL_CLOSE_EVENT:
    // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Runtime/InteropServices/PosixSignalRegistration.Windows.cs#L15-L22
    internal static PosixSignal[] Signals => [PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP];

    private readonly CancellationTokenSource _stop = new();
    private readonly PosixSignalRegistration[] _registrations;
    private readonly object _lock = new();
    private bool _disposed;
    private bool _endsProcess;

    public ShutdownSignal()
    {
        _registrations = [.. Signals.Select(signal => PosixSignalRegistration.Create(signal, OnSignal))];
    }

    /// <summary>
    /// Gets a token that is canceled when a stop request arrives.
    /// </summary>
    public CancellationToken Token => _stop.Token;

    /// <summary>
    /// Makes sure that this process, and the processes it starts, receive CTRL+C on Windows.
    /// </summary>
    /// <remarks>
    /// A process inherits the "ignore CTRL+C" state from its parent, for example when the parent was started with
    /// <c>CREATE_NEW_PROCESS_GROUP</c>, and Windows then silently drops <c>CTRL_C_EVENT</c> for it and for the processes
    /// it starts. <c>SetConsoleCtrlHandler(NULL, FALSE)</c> clears that state
    /// (<see href="https://learn.microsoft.com/windows/console/setconsolectrlhandler"/>), as the Aspire CLI does at
    /// startup.
    /// </remarks>
    public static void ReenableCtrlC()
    {
        if (OperatingSystem.IsWindows())
        {
            SetConsoleCtrlHandler(nint.Zero, add: false);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_endsProcess)
            {
                // Windows does not unregister a handler while one runs, and OnSignal does not return, so disposing the
                // registrations would wait for it forever. The process is exiting, so nothing needs them.
                return;
            }
        }

        foreach (var registration in _registrations)
        {
            registration.Dispose();
        }

        _stop.Dispose();
    }

    private void OnSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        try
        {
            // Run the cancellation callbacks on the thread pool rather than on the thread that delivers the signal.
            _ = _stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // A signal that arrives while the host is exiting needs no handling.
        }

        // When a console closes or Windows shuts down, Windows ends the process as soon as this handler returns, even though
        // the signal is canceled, or after a timeout of its own (about five seconds for a console that closes):
        // https://learn.microsoft.com/windows/console/handlerroutine#timeouts
        // So the handler keeps this thread until the host has stopped the watcher, reported the cleanup, and exited with its
        // own exit code, as .NET's ConsoleLifetime does:
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs
        if (OperatingSystem.IsWindows() && context.Signal is PosixSignal.SIGHUP or PosixSignal.SIGTERM)
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _endsProcess = true;
            }

            Thread.Sleep(Timeout.Infinite);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(nint handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);
}
