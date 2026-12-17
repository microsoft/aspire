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
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(nint handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);
}
