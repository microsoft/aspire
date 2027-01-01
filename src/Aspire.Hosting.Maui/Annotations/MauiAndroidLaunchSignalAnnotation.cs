// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Maui.Annotations;

/// <summary>
/// Annotation carrying the path of the file that an Android launch writes once MSBuild has deployed the app
/// and computed the command that starts it.
/// </summary>
/// <remarks>
/// Android resources launch through <c>dotnet run</c>, which keeps running for the lifetime of the app while
/// <c>Microsoft.Android.Run</c> streams the app's logcat output. The generated Android targets file writes this
/// file after <c>ComputeRunArguments</c>, so its presence tells the build queue that the launch process has
/// finished its MSBuild work. The file also records how to reach the app on the device, which the stop command
/// uses to stop the app.
/// </remarks>
internal sealed class MauiAndroidLaunchSignalAnnotation(IFileSystemService fileSystemService) : IResourceAnnotation
{
    private readonly Lazy<string> _filePath = new(() => Path.Combine(
        fileSystemService.TempDirectory.CreateTempSubdirectory("aspire-maui-android-launch").Path,
        "launch-signal.txt"));

    // Serializes the start of a launch with the cleanup that follows a stop of the previous one.
    private readonly SemaphoreSlim _launchLock = new(1, 1);
    private int _launchId;

    /// <summary>
    /// Gets the path of the launch signal file.
    /// </summary>
    public string FilePath => _filePath.Value;

    /// <summary>
    /// Gets the identifier of the resource's current launch. It changes each time a launch begins.
    /// </summary>
    public int LaunchId => Volatile.Read(ref _launchId);

    /// <summary>
    /// Marks the beginning of a new launch. A cleanup that is already running for the previous launch
    /// finishes first, and one that has not started yet is skipped.
    /// </summary>
    public async Task BeginLaunchAsync(CancellationToken cancellationToken)
    {
        await _launchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _launchId);
        }
        finally
        {
            _launchLock.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="cleanup"/> for the launch identified by <paramref name="launchId"/>, unless a
    /// newer launch has begun. A stop and the start that follows it both act on the same package on the
    /// same device, so a cleanup that ran after that start would stop the newly launched app.
    /// </summary>
    /// <returns><see langword="true"/> when the cleanup ran; <see langword="false"/> when a newer launch made it obsolete.</returns>
    public async Task<bool> RunCleanupForLaunchAsync(int launchId, Func<CancellationToken, Task> cleanup, CancellationToken cancellationToken)
    {
        await _launchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (LaunchId != launchId)
            {
                return false;
            }

            await cleanup(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _launchLock.Release();
        }
    }
}
