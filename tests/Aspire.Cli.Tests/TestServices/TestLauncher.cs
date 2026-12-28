// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// A real child process that stands in for the host which launched a <c>--follow</c> command. Disposing
/// kills it, so a test cannot leave it running whether it passes or fails.
/// </summary>
internal sealed class TestLauncher : IDisposable
{
    /// <summary>The launcher watchdog's poll interval, as advanced on a fake clock.</summary>
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromSeconds(1);

    private readonly Process _process = TestProcesses.StartLongRunning();

    public int Id => _process.Id;

    /// <summary>The start time in the <c>ASPIRE_CLI_PARENT_STARTED</c> domain (whole Unix seconds).</summary>
    public long StartTimeUnixSeconds => ProcessStartTimeHelper.TryGetRuntimeProcessStartTimeUnixSeconds(Id)
        ?? throw new InvalidOperationException($"Could not read the start time of process {Id}.");

    /// <summary>The start time in the <c>ASPIRE_CLI_PARENT_STARTED_STABLE</c> domain.</summary>
    public long StableStartTimeMilliseconds => ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(Id)
        ?? throw new InvalidOperationException($"Could not read the start time of process {Id}.");

    /// <summary>
    /// Builds an environment that identifies a launcher to the command under test. Register it as the
    /// <see cref="IEnvironment"/> service rather than setting process-wide variables, which tests running
    /// in parallel would observe.
    /// </summary>
    public static TestEnvironment CreateEnvironment(int processId, long? startTimeUnixSeconds = null, long? stableStartTimeMilliseconds = null)
        => new(new Dictionary<string, string?>
        {
            [KnownConfigNames.CliParentProcessId] = processId.ToString(CultureInfo.InvariantCulture),
            [KnownConfigNames.CliParentProcessStarted] = startTimeUnixSeconds?.ToString(CultureInfo.InvariantCulture),
            [KnownConfigNames.CliParentProcessStartedStable] = stableStartTimeMilliseconds?.ToString(CultureInfo.InvariantCulture)
        });

    /// <summary>
    /// Builds an environment naming a launcher that has already exited.
    /// </summary>
    public static TestEnvironment CreateExitedEnvironment()
    {
        using var exited = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? "dotnet",
            ArgumentList = { "--info" },
            // Not redirected: nothing reads the output, and an undrained redirected pipe could block the
            // child before it exits.
            UseShellExecute = false,
        })!;
        exited.WaitForExit();

        return CreateEnvironment(exited.Id);
    }

    public void Kill()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }
    }

    /// <summary>
    /// Advances the fake clock one poll interval at a time until <paramref name="task"/> completes. A
    /// single advance is not enough: the monitor creates its timer asynchronously, and an advance that
    /// happens before then produces no tick.
    /// </summary>
    public static async Task AdvanceUntilCompletedAsync(FakeTimeProvider timeProvider, Task task)
    {
        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutDuration);
        while (!task.IsCompleted)
        {
            timeProvider.Advance(s_pollInterval);
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token));
            timeout.Token.ThrowIfCancellationRequested();
        }
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
    }
}
