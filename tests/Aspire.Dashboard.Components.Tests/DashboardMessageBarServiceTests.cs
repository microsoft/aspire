// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests;

[TestClass]
public class DashboardMessageBarServiceTests
{
    [TestMethod]
    public async Task ShowAsync_ResultCompletesBeforeVisible_Throws()
    {
        var result = new TestMessageBarResult(MessageBarCloseReason.Programmatic);
        var opened = new TaskCompletionSource<IMessageBarInstance>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DashboardMessageBarService.WaitForVisibleAsync(
            opened.Task,
            Task.FromResult<MessageBarResult>(result)).WaitAsync(TimeSpan.FromSeconds(1)));

        Assert.AreEqual("The message bar closed before becoming visible.", exception.Message);
    }
}

internal sealed class TestMessageBarResult(MessageBarCloseReason reason, object? data = null) : MessageBarResult(reason, data);