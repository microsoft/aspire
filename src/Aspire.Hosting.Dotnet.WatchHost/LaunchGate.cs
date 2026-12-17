// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Hashing;
using System.Text;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Launches the replicas of a project one at a time until the project has launched once.
/// </summary>
/// <remarks>
/// <para>
/// The watcher creates one browser refresh server per web project and hands it to a concurrent launch before the first
/// launch has started it, so that launch fails with "Server not started"
/// (<see href="https://github.com/dotnet/sdk/issues/57568"/>).
/// The caller creates a marker file once the watcher has started the project. Until then, each proxy holds a named
/// mutex derived from the marker path from its launch request until the marker exists or its connection ends.
/// </para>
/// <para>
/// The mutex is visible to the current user only, but in every session: on Unix a session is the process's session ID,
/// and replicas started by DCP need not share one.
/// </para>
/// </remarks>
internal sealed class LaunchGate : IDisposable
{
    // Launches of a web project take seconds, so a short interval adds little to the next replica's start.
    private static readonly TimeSpan s_markerPollInterval = TimeSpan.FromMilliseconds(200);

    private readonly string _markerPath;

    // Completed when the gate is released. Completing it is idempotent, and unlike an event it needs no disposal while
    // the thread that owns the mutex may still be waiting for it.
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LaunchGate(string markerPath) => _markerPath = markerPath;

    /// <summary>
    /// Waits for the project's launch turn. Returns <see langword="null"/> when the project has already launched, so no
    /// turn is needed.
    /// </summary>
    public static async Task<LaunchGate?> EnterAsync(string markerPath, CancellationToken cancellationToken)
    {
        if (File.Exists(markerPath))
        {
            return null;
        }

        var gate = new LaunchGate(markerPath);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A mutex belongs to the thread that acquired it, so one dedicated thread holds it for the gate's lifetime.
        var owner = new Thread(() => gate.HoldMutex(acquired))
        {
            IsBackground = true,
            Name = "dotnet-watch launch gate"
        };
        owner.Start();

        try
        {
            await acquired.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // After a canceled wait the owner thread hands the mutex on as soon as it gets it.
            gate.Dispose();
            throw;
        }

        if (File.Exists(markerPath))
        {
            gate.Dispose();
            return null;
        }

        return gate;
    }

    /// <summary>
    /// Releases the gate once the project has launched or <paramref name="connection"/> has completed.
    /// </summary>
    /// <remarks>
    /// Polls for the marker instead of waiting for a file-system notification: notifications can be coalesced, dropped
    /// (for example when the inotify watch limit is exhausted), or not raised for how the file appeared, and a missed
    /// one would hold the project's other replicas until this connection ends.
    /// </remarks>
    public async Task ReleaseAfterLaunchAsync(Task connection)
    {
        try
        {
            while (!File.Exists(_markerPath) && !connection.IsCompleted)
            {
                await Task.WhenAny(Task.Delay(s_markerPollInterval), connection).ConfigureAwait(false);
            }
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>
    /// Releases the gate. A gate that is still waiting for its turn releases the mutex as soon as it gets it.
    /// </summary>
    public void Dispose() => _released.TrySetResult();

    /// <summary>
    /// Gets the mutex name for a marker path. Every replica of the project computes the same name. The path is hashed
    /// because mutex names are length-limited and cannot contain <c>\</c> on Windows.
    /// </summary>
    internal static string GetMutexName(string markerPath) =>
        "aspire-watch-" + Convert.ToHexString(XxHash3.Hash(Encoding.UTF8.GetBytes(markerPath)));

    /// <summary>
    /// Gets the options of the gate's mutex: the current user's, in every session.
    /// </summary>
    internal static NamedWaitHandleOptions MutexOptions { get; } = new() { CurrentUserOnly = true, CurrentSessionOnly = false };

    private void HoldMutex(TaskCompletionSource acquired)
    {
        try
        {
            using var mutex = new Mutex(GetMutexName(_markerPath), MutexOptions);
            try
            {
                mutex.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // The previous holder exited without releasing the mutex, for example because it was killed. This
                // thread owns the mutex now.
            }

            acquired.TrySetResult();
            _released.Task.Wait();
            mutex.ReleaseMutex();
        }
        catch (Exception ex)
        {
            // An exception must not escape this thread, which would end the process.
            acquired.TrySetException(ex);
        }
    }
}
