// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Pages;

public partial class ConsoleLogsTests
{
    [TestMethod]
    [DataRow(KnownResourceState.Running)]
    [DataRow(KnownResourceState.Waiting)]
    [DataRow(KnownResourceState.Finished)]
    public async Task TerminalResource_AlwaysShowsLogsAndConsoleOptions(KnownResourceState state)
    {
        var logs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resource = TerminalSetupHelpers.CreateTerminalResource("shell", state: state);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>(),
            consoleLogsChannelProvider: _ => logs);
        SetupConsoleLogsServices(client);
        JSInterop.SetupVoid("Microsoft.FluentUI.Blazor.Components.Select.Initialize", _ => true).SetVoidResult();
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl(resource.Name));
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var cut = Render<Components.Pages.ConsoleLogs>(builder => builder
            .Add(p => p.ResourceName, resource.Name)
            .Add(p => p.ViewportInformation, viewport));

        await logs.Writer.WriteAsync([new ResourceLogLine(1, "startup output", false)]);
        cut.WaitForAssertion(() =>
        {
            var viewer = cut.FindComponent<LogViewer>();
            Assert.ContainsSingle(l => l.RawContent == "startup output", viewer.Instance.LogEntries!.GetEntries());
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.AreEqual("console-logs-search", cut.FindComponent<FluentTextInput>().Instance.Name);
            var expectedMenuItems = new List<string?>
            {
                Resources.ConsoleLogs.DownloadLogs,
                viewer.Instance.ShowTimestamp ? Resources.ConsoleLogs.ConsoleLogsTimestampHide : Resources.ConsoleLogs.ConsoleLogsTimestampShow
            };
            if (viewer.Instance.ShowTimestamp)
            {
                // UTC timestamps option is only shown when timestamps are shown.
                expectedMenuItems.Add(Resources.ConsoleLogs.ConsoleLogsTimestampShowUtc);
            }
            expectedMenuItems.Add(viewer.Instance.NoWrapLogs ? Resources.ConsoleLogs.ConsoleLogsWrapLogs : Resources.ConsoleLogs.ConsoleLogsNoWrapLogs);

            Assert.AreSequenceEqual(
                expectedMenuItems,
                cut.Instance.LogsMenuItemsForTest.Where(i => !i.IsDivider).Select(i => i.Text));
        });
    }
}
