// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayProcessIdentityTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task AnExactLiveLifetimeWaitsUntilCancelled()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new TrayProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var wait = identity.WaitForExitAsync(cancellation.Token);
        Assert.IsFalse(wait.IsCompleted);

        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        Assert.IsFalse(process.HasExited);
    }

    [TestMethod]
    public async Task AReusedPidCompletesWithoutWaitingForTheNewLifetime()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new TrayProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks - 1);

        await identity.WaitForExitAsync(TestContext.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);

        Assert.IsFalse(process.HasExited);
    }
}
