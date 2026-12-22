// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Utils;

public class FileDeleteHelperTests(ITestOutputHelper outputHelper)
{
    [Fact]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Windows file sharing semantics are required.")]
    public async Task DeleteDirectoryWithRetryAsync_DeletesDirectoryOnceTransientLockIsReleased()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("server").FullName;
        var filePath = Path.Combine(directory, "Aspire.Hosting.dll");
        await File.WriteAllTextAsync(filePath, "assembly");
        var timeProvider = new FakeTimeProvider();

        using var lockingStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var deleteTask = FileDeleteHelper.DeleteDirectoryWithRetryAsync(directory, timeProvider, TestContext.Current.CancellationToken);

        Assert.False(deleteTask.IsCompleted);
        Assert.True(Directory.Exists(directory));

        lockingStream.Dispose();
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await deleteTask.DefaultTimeout();

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Windows file sharing semantics are required.")]
    public async Task DeleteDirectoryWithRetryAsync_DeletesDirectoryWhenLockIsReleasedAfterSeveralSeconds()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("server").FullName;
        var filePath = Path.Combine(directory, "Aspire.Hosting.dll");
        await File.WriteAllTextAsync(filePath, "assembly");
        var timeProvider = new RetryObservingTimeProvider();

        using var lockingStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var deleteTask = FileDeleteHelper.DeleteDirectoryWithRetryAsync(directory, timeProvider, TestContext.Current.CancellationToken);

        await AdvanceRetriesAsync(timeProvider, deleteTask, TimeSpan.FromSeconds(5));
        Assert.False(deleteTask.IsCompleted);
        lockingStream.Dispose();

        await AdvanceRetriesAsync(timeProvider, deleteTask, TimeSpan.FromSeconds(5));
        await deleteTask.DefaultTimeout();

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Windows file sharing semantics are required.")]
    public async Task DeleteDirectoryWithRetryAsync_ThrowsWhenLockOutlastsRetryBudget()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("server").FullName;
        var filePath = Path.Combine(directory, "Aspire.Hosting.dll");
        await File.WriteAllTextAsync(filePath, "assembly");
        var timeProvider = new RetryObservingTimeProvider();

        using (new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var deleteTask = FileDeleteHelper.DeleteDirectoryWithRetryAsync(directory, timeProvider, TestContext.Current.CancellationToken);

            var advanced = await AdvanceRetriesAsync(timeProvider, deleteTask, TimeSpan.FromSeconds(30));

            Assert.InRange(advanced, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10.5));
            var exception = await Assert.ThrowsAnyAsync<Exception>(() => deleteTask).DefaultTimeout();
            Assert.True(exception is IOException or UnauthorizedAccessException, exception.ToString());
        }

        Assert.Equal("assembly", await File.ReadAllTextAsync(filePath));
    }

    // Advances fake time one retry at a time. Each step waits until the helper has made its next delete
    // attempt and registered the following delay (or finished), so the helper observes every advance.
    private static async Task<TimeSpan> AdvanceRetriesAsync(RetryObservingTimeProvider timeProvider, Task deleteTask, TimeSpan limit)
    {
        var step = TimeSpan.FromMilliseconds(250);
        var advanced = TimeSpan.Zero;

        while (advanced < limit)
        {
            var nextDelay = timeProvider.WaitForDelayAsync();
            if (await Task.WhenAny(deleteTask, nextDelay).DefaultTimeout() == deleteTask)
            {
                break;
            }

            timeProvider.Advance(step);
            advanced += step;
        }

        return advanced;
    }

    private sealed class RetryObservingTimeProvider : FakeTimeProvider
    {
        private readonly SemaphoreSlim _timerCreated = new(0);

        public Task WaitForDelayAsync() => _timerCreated.WaitAsync();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.Release();
            return timer;
        }
    }
}
