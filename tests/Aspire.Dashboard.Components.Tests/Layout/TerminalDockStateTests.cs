// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Layout;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
public sealed class TerminalDockStateTests
{
    [TestMethod]
    public void Update_TracksVisibleResourceAndRaisesOnlyForChanges()
    {
        var state = new TerminalDockState();
        var changeCount = 0;
        state.Changed += () => changeCount++;

        state.Update(isVisible: true, resourceName: "frontend");
        state.Update(isVisible: true, resourceName: "frontend");

        Assert.IsTrue(state.IsResourceOpen("frontend"));
        Assert.IsFalse(state.IsResourceOpen("worker"));
        Assert.AreEqual(1, changeCount);

        state.Update(isVisible: false, resourceName: null);

        Assert.IsFalse(state.IsResourceOpen("frontend"));
        Assert.AreEqual(2, changeCount);
    }
}
