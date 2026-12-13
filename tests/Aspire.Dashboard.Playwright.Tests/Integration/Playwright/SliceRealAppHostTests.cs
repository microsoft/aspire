// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Aspire.TestUtilities;
using Aspire.Templates.Tests;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
[UseCulture("en-US")]
public sealed class SliceRealAppHostTests(PlaywrightFixture playwrightFixture) : IClassFixture<PlaywrightFixture>
{
    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task SelectedSliceShowsInBannerAndStartsOnlyItsExecutable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.SliceAppHost>(
            new DistributedApplicationTestingBuilderOptions { EnableDashboard = true }, []);
        var frontend = builder.AddSlice("frontend");
        var backend = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = frontend.Name;

        var command = OperatingSystem.IsWindows() ? "ping.exe" : "sleep";
        string[] args = OperatingSystem.IsWindows() ? ["-t", "127.0.0.1"] : ["120"];
        builder.AddExecutable("frontend-service", command, AppContext.BaseDirectory, args).WithSlices(frontend);
        builder.AddExecutable("backend-service", command, AppContext.BaseDirectory, args).WithSlices(backend);

        await using var app = await builder.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken).WaitAsync(TestConstants.LongTimeoutTimeSpan, cancellationToken);
        var dashboardUri = await app.GetDashboardUrlAsync(cancellationToken);
        await using var context = await playwrightFixture.CreateContextAsync(new BrowserNewContextOptions { Locale = "en-US" });
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync(dashboardUri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded });

        await Assertions.Expect(page.Locator(".resource-slice-banner .resource-slice-name")).ToHaveTextAsync("frontend",
            new() { Timeout = TestConstants.LongTimeoutDuration });
        await Assertions.Expect(DashboardResourceAssertions.RowState(GetResourceRow("frontend-service"), "Running")).ToBeVisibleAsync(
            new() { Timeout = TestConstants.LongTimeoutDuration });
        await Assertions.Expect(DashboardResourceAssertions.RowState(GetResourceRow("backend-service"), "Not started")).ToBeVisibleAsync();

        ILocator GetResourceRow(string name) =>
            page.Locator(".resource-row").Filter(new() { Has = page.GetByText(name, new() { Exact = true }) });
    }
}
