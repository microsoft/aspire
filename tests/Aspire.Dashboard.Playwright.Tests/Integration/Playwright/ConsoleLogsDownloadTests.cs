// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Dashboard.Tests.Shared;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class ConsoleLogsDownloadTests(ConsoleLogsDownloadTests.ConsoleLogsDownloadDashboardServerFixture fixture)
    : PlaywrightTestsBase<ConsoleLogsDownloadTests.ConsoleLogsDownloadDashboardServerFixture>(fixture)
{
    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task DownloadAsCsv_SelectedResource_DownloadsCsvWithLogRow()
    {
        var resourceName = MockDashboardClient.TestResource1.Name;

        await RunTestAsync(async page =>
        {
            await page.GotoAsync("/consolelogs").DefaultTimeout();
            await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();

            await page.Locator($"[data-resource-name='{resourceName}'] .resource-row-link").ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex($"/consolelogs/resource/{resourceName}$"));

            // Wait until the line is rendered so the download includes it rather than an empty log.
            await Assertions.Expect(page.GetByText(ConsoleLogsDownloadDashboardServerFixture.LogMessage).First).ToBeVisibleAsync();

            // Scope to the page toolbar: the header's dashboard settings button has the same accessible name.
            var toolbar = page.GetByRole(AriaRole.Toolbar, new() { Name = Resources.ControlsStrings.PageToolbarLandmark, Exact = true });
            await toolbar.GetByRole(AriaRole.Button, new() { Name = Resources.ConsoleLogs.ConsoleLogsSettings, Exact = true }).ClickAsync();
            // "Download logs" is a parent item; its submenu holds the text and CSV choices.
            await page.GetByRole(AriaRole.Menuitem, new() { Name = Resources.ConsoleLogs.DownloadLogs, Exact = true }).ClickAsync();
            var csvItem = page.GetByRole(AriaRole.Menuitem, new() { Name = Resources.ConsoleLogs.DownloadLogsAsCsv, Exact = true });
            await Assertions.Expect(csvItem).ToBeVisibleAsync();

            var download = await page.RunAndWaitForDownloadAsync(() => csvItem.ClickAsync());

            // The file name is "{resource}-{yyyyMMddHHmmss}.csv" in the browser's local time. The exact
            // timestamp depends on the clock, so check its shape here; the 24-hour hour is asserted with a
            // fixed clock in the bUnit ConsoleLogsTests.
            var fileNameMatch = Regex.Match(download.SuggestedFilename, $@"^{Regex.Escape(resourceName)}-(\d{{14}})\.csv$");
            Assert.True(fileNameMatch.Success, $"Unexpected file name: {download.SuggestedFilename}");
            Assert.True(DateTime.TryParseExact(fileNameMatch.Groups[1].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

            var path = await download.PathAsync();
            // UTF-8 decoding with BOM detection strips the BOM the serializer writes for spreadsheet apps.
            var csv = await File.ReadAllTextAsync(path, Encoding.UTF8);
            Assert.Equal(
                "Resource,Timestamp,Message\r\n" +
                $"{resourceName},2025-01-01T00:00:00.0000000Z,{ConsoleLogsDownloadDashboardServerFixture.LogMessage}\r\n",
                csv);
        });
    }

    public sealed class ConsoleLogsDownloadDashboardServerFixture : DashboardServerFixture
    {
        public const string LogMessage = "Hello from the CSV export test";

        private readonly Channel<IReadOnlyList<ResourceViewModelChange>> _resourceUpdates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();

        protected override IReadOnlyList<ResourceViewModel> Resources => [MockDashboardClient.TestResource1];

        protected override void ConfigureServices(IServiceCollection services)
        {
            // Resources still come from the base fixture's repository; this client only supplies console logs.
            // Each subscription gets its own pre-filled channel because a channel can only be read once and
            // the page resubscribes when the selected resource changes. The channel is left open, like a
            // running resource, so the page keeps showing "watching logs" rather than "finished".
            var client = new TestDashboardClient(
                isEnabled: true,
                resourceChannelProvider: () => _resourceUpdates,
                initialResources: [MockDashboardClient.TestResource1],
                consoleLogsChannelProvider: _ =>
                {
                    var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
                    channel.Writer.TryWrite([new ResourceLogLine(1, $"2025-01-01T00:00:00.000Z {LogMessage}", IsErrorMessage: false)]);
                    return channel;
                });
            services.AddSingleton<IDashboardClient>(client);
        }
    }
}
