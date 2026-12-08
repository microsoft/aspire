// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class SummaryDetailsViewTests : DashboardTestContext
{
    [Theory]
    [InlineData(Orientation.Horizontal, Orientation.Vertical, 0.75f)]
    [InlineData(Orientation.Vertical, Orientation.Horizontal, 0.25f)]
    public async Task OpenDetails_RestoresSizeForSavedOrientation(Orientation initialOrientation, Orientation savedOrientation, float expectedFraction)
    {
        const string viewKey = "test-view";
        var storage = new TestLocalStorage();
        await storage.SetUnprotectedAsync(BrowserStorageKeys.SplitterOrientationKey(viewKey), savedOrientation);
        await storage.SetUnprotectedAsync(BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation.Horizontal), 0.25f);
        await storage.SetUnprotectedAsync(BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation.Vertical), 0.75f);
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        FluentUISetupHelpers.SetupFluentButton(this);
        JSInterop.SetupModule(invocation => invocation.Arguments[0] is string path && path.Contains(nameof(FluentMultiSplitter), StringComparison.Ordinal));

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        SummaryDetailsSize? restoredSize = null;
        var cut = Render<SummaryDetailsView<string>>(p => p
            .AddCascadingValue(viewport)
            .Add(c => c.ViewKey, viewKey)
            .Add(c => c.Orientation, initialOrientation)
            .Add(c => c.SelectedValue, "details")
            .Add(c => c.ShowDetails, true)
            .Add(c => c.OnResize, size =>
            {
                restoredSize = size;
            }));

        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(savedOrientation, expectedFraction), restoredSize));
    }

    [Theory]
    [InlineData(true, 0.5f)]
    [InlineData(false, 1f)]
    public void OpenAndCloseDetails_ReportsEffectiveSummaryWidth(bool isDesktop, float expectedOpenFraction)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        JSInterop.SetupModule(invocation => invocation.Arguments[0] is string path && path.Contains(nameof(FluentMultiSplitter), StringComparison.Ordinal));

        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        SummaryDetailsSize? reportedSize = null;
        var cut = Render<SummaryDetailsView<string>>(p => p
            .AddCascadingValue(viewport)
            .Add(c => c.SelectedValue, "details")
            .Add(c => c.RememberSize, false)
            .Add(c => c.RememberOrientation, false)
            .Add(c => c.ShowDetails, true)
            .Add(c => c.OnResize, size => reportedSize = size));

        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(Orientation.Horizontal, expectedOpenFraction), reportedSize));

        cut.Render(p => p.Add(c => c.ShowDetails, false));
        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(Orientation.Horizontal, 1), reportedSize));
    }

    [Fact]
    public void OpenDetails_ReportsEffectiveSummaryWidthWhenViewportChanges()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        JSInterop.SetupModule(invocation => invocation.Arguments[0] is string path && path.Contains(nameof(FluentMultiSplitter), StringComparison.Ordinal));

        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var mobile = desktop with { IsDesktop = false };
        SummaryDetailsSize? reportedSize = null;
        void SetParameters(ComponentParameterCollectionBuilder<CascadingValue<ViewportInformation>> p, ViewportInformation viewport)
        {
            p.Add(c => c.Value, viewport)
                .AddChildContent<SummaryDetailsView<string>>(p => p
                    .Add(c => c.SelectedValue, "details")
                    .Add(c => c.RememberSize, false)
                    .Add(c => c.RememberOrientation, false)
                    .Add(c => c.ShowDetails, true)
                    .Add(c => c.OnResize, size => reportedSize = size));
        }

        var cut = Render<CascadingValue<ViewportInformation>>(p => SetParameters(p, desktop));

        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(Orientation.Horizontal, 0.5f), reportedSize));
        cut.Render(p => SetParameters(p, mobile));
        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(Orientation.Horizontal, 1), reportedSize));
        cut.Render(p => SetParameters(p, desktop));
        cut.WaitForAssertion(() => Assert.Equal(new SummaryDetailsSize(Orientation.Horizontal, 0.5f), reportedSize));
    }
}
