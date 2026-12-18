// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using System.Text.RegularExpressions;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Aspire.TestUtilities;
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
    public async Task SelectedSliceWaitsUntilExcludedDependencyIsStartedManually()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.SliceAppHost>(
            new DistributedApplicationTestingBuilderOptions { EnableDashboard = true }, []);
        var frontend = builder.AddSlice("frontend");
        var backend = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = frontend.Name;

        var command = OperatingSystem.IsWindows() ? "ping.exe" : "sleep";
        string[] args = OperatingSystem.IsWindows() ? ["-t", "127.0.0.1"] : ["120"];
        var dependency = builder.AddExecutable("backend-service", command, AppContext.BaseDirectory, args).WithSlices(backend);
        builder.AddExecutable("frontend-service", command, AppContext.BaseDirectory, args)
            .WithSlices(frontend)
            .WaitFor(dependency);

        await using var app = await builder.BuildAsync(cancellationToken);
        using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupTimeout.CancelAfter(TestConstants.ExtraLongTimeoutTimeSpan);
        var startup = app.StartAsync(startupTimeout.Token);

        // The Dashboard can serve requests before the AppHost finishes waiting for the frontend's dependency.
        var dashboardReady = await app.ResourceNotifications.WaitForResourceHealthyAsync("aspire-dashboard", WaitBehavior.WaitOnResourceUnavailable, startupTimeout.Token);
        var dashboard = Assert.IsAssignableFrom<IResourceWithEndpoints>(dashboardReady.Resource);
        var token = Assert.IsType<string>(builder.Configuration["AppHost:BrowserToken"]);
        var dashboardUri = new Uri(new Uri(dashboard.GetEndpoint("http").Url), $"/login?t={Uri.EscapeDataString(token)}");
        await using var context = await playwrightFixture.CreateContextAsync(new BrowserNewContextOptions { Locale = "en-US" });
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync(dashboardUri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded });

        var pane = page.Locator(".resource-pane:visible");
        var frontendLink = pane.GetByRole(AriaRole.Link, new() { Name = "frontend-service", Exact = true });
        var backendLink = pane.GetByRole(AriaRole.Link, new() { Name = "backend-service", Exact = true });
        var stateTimeout = new LocatorAssertionsToHaveAccessibleDescriptionOptions { Timeout = TestConstants.LongTimeoutDuration };
        await Assertions.Expect(page.Locator(".resource-slice-banner .resource-slice-name")).ToHaveTextAsync("frontend",
            new() { Timeout = TestConstants.LongTimeoutDuration });
        await Assertions.Expect(frontendLink).ToHaveAccessibleDescriptionAsync(new Regex("^Waiting;"), stateTimeout);
        await Assertions.Expect(backendLink).ToHaveAccessibleDescriptionAsync(new Regex("^Not in slice;"), stateTimeout);
        await Assertions.Expect(pane.Locator("[data-resource-drag-handle]")).ToHaveCountAsync(0);

        await frontendLink.ClickAsync();
        await page.Locator(".overview-status-grid").GetByRole(AriaRole.Link, new() { Name = "backend-service", Exact = true }).ClickAsync();
        await page.Locator(".overview-status-actions").GetByRole(AriaRole.Button, new() { Name = "Start", Exact = true }).ClickAsync();

        await Task.WhenAll(
            Assertions.Expect(frontendLink).ToHaveAccessibleDescriptionAsync(new Regex("^Running;"), stateTimeout),
            Assertions.Expect(backendLink).ToHaveAccessibleDescriptionAsync(new Regex("^Running;"), stateTimeout));
        await startup;
    }
}
