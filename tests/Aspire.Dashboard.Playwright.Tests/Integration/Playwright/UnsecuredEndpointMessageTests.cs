// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Dashboard.Utils;
using Aspire.Hosting;
using Aspire.TestUtilities;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class UnsecuredEndpointMessageTests(PlaywrightFixture playwrightFixture) : IClassFixture<PlaywrightFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task DismissedMessage_StaysHiddenOnDashboardWithDifferentPort(bool legacy)
    {
        await using var firstDashboard = CreateDashboard();
        await using var secondDashboard = CreateDashboard();
        await firstDashboard.StartAsync();
        await secondDashboard.StartAsync();

        var firstBaseUrl = firstDashboard.FrontendSingleEndPointAccessor().GetResolvedAddress();
        var secondBaseUrl = secondDashboard.FrontendSingleEndPointAccessor().GetResolvedAddress();
        Assert.NotEqual(new Uri(firstBaseUrl).Port, new Uri(secondBaseUrl).Port);

        // Both dashboards are opened in the same browser context. Cookies are scoped to the host and shared across
        // ports, while local storage is scoped to each origin, which includes the port.
        await using var context = await playwrightFixture.CreateContextAsync(new BrowserNewContextOptions());
        await context.AddCookiesAsync([new Cookie { Name = "Aspire_Dashboard_Experience", Value = legacy ? "legacy" : "new", Url = firstBaseUrl }]);

        // Record each result of the dismissed cookie check so the test knows when the layout has decided whether to
        // show the message, rather than asserting that the message is hidden before the layout has finished loading.
        await context.AddInitScriptAsync("""
            (() => {
                window.__aspireDismissedCookieChecks = [];
                let wrapped;
                Object.defineProperty(window, 'isMessageDismissedCookieSet', {
                    configurable: true,
                    get() { return wrapped; },
                    set(value) {
                        wrapped = name => {
                            const result = value(name);
                            window.__aspireDismissedCookieChecks.push(result);
                            return result;
                        };
                    }
                });
            })();
            """);

        var page = await context.NewPageAsync();
        var path = legacy ? "/legacy/structuredlogs" : "/structuredlogs";
        var message = page.Locator(".dashboard-message-bar").Filter(new() { HasText = Resources.Layout.MessageUnsecuredEndpointTitle });

        await page.GotoAsync(firstBaseUrl + path);
        await Assertions.Expect(message).ToBeVisibleAsync();

        await message.GetByRole(AriaRole.Button, new() { Name = Resources.Dialogs.NotificationEntryDismiss, Exact = true }).ClickAsync();
        await Assertions.Expect(message).ToHaveCountAsync(0);
        await page.WaitForFunctionAsync(
            "name => document.cookie.split(';').some(c => c.trim() === `${name}=true`)",
            BrowserStorageKeys.UnsecuredEndpointMessageDismissedCookie);

        await page.GotoAsync(secondBaseUrl + path);
        await page.WaitForFunctionAsync("() => window.__aspireDismissedCookieChecks.length > 0");

        var dismissedCookieChecks = await page.EvaluateAsync<bool[]>("() => window.__aspireDismissedCookieChecks");
        Assert.Equal([true], dismissedCookieChecks);
        Assert.Null(await page.EvaluateAsync<string?>(
            "key => localStorage.getItem(key)",
            BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey));
        await Assertions.Expect(message).ToHaveCountAsync(0);
    }

    private static DashboardWebApplication CreateDashboard()
    {
        var configuration = new Dictionary<string, string?>
        {
            [DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "http://127.0.0.1:0",
            [DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0",
            [DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = nameof(OtlpAuthMode.Unsecured),
            [DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey] = nameof(FrontendAuthMode.Unsecured)
        };

        return DashboardServerFixture.CreateDashboardApp(configuration);
    }
}
