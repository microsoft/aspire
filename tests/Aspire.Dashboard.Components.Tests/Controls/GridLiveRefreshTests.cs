// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls.Grid;
using Microsoft.AspNetCore.InternalTesting;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class GridLiveRefreshTests
{
    [Fact]
    public async Task RequestRefreshAsync_RefreshFails_QueuedRefreshStillRuns()
    {
        var liveRefresh = new GridLiveRefresh();
        var activeRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedRefreshCount = 0;

        var failing = liveRefresh.RequestRefreshAsync(() => activeRefresh.Task);
        var queued = liveRefresh.RequestRefreshAsync(() =>
        {
            queuedRefreshCount++;
            return Task.CompletedTask;
        });
        Assert.Equal(0, queuedRefreshCount);

        activeRefresh.SetException(new InvalidOperationException("Refresh failed."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing).DefaultTimeout();
        await queued.DefaultTimeout();
        Assert.Equal(1, queuedRefreshCount);
    }
}
