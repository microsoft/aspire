// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public class LogLevelColumnHeaderTests : PlaywrightTestsBase<DashboardServerFixture>
{
    public LogLevelColumnHeaderTests(DashboardServerFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Keyboard_OpenFilter_TabMovesThroughLevelsAndEscapeRestoresFocus()
    {
        await RunTestAsync(async page =>
        {
            await page.GotoAsync("/structuredlogs").DefaultTimeout();
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "TestResource", Exact = true })).ToBeVisibleAsync();
            await page.EvaluateAsync("() => customElements.whenDefined('fluent-button')");

            // The header button is also a grid column header, whose Tab handler moves focus to the next header. Opening
            // the filter must move focus into it so the levels are reachable from the keyboard.
            var levelHeader = page.Locator("thead").GetByRole(AriaRole.Button).Filter(new() { HasText = StructuredLogs.StructuredLogsLevelColumnHeader });
            await levelHeader.FocusAsync();
            await Assertions.Expect(levelHeader).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Enter");

            var filter = page.GetByRole(AriaRole.Group, new() { Name = StructuredLogs.StructuredLogsLevelColumnHeader, Exact = true });
            await Assertions.Expect(filter).ToBeVisibleAsync();
            await Assertions.Expect(filter.GetByRole(AriaRole.Checkbox, new() { Name = ControlsStrings.LabelAll, Exact = true })).ToBeFocusedAsync();

            await page.Keyboard.PressAsync("Tab");
            var trace = filter.GetByRole(AriaRole.Checkbox, new() { Name = nameof(LogLevel.Trace), Exact = true });
            await Assertions.Expect(trace).ToBeFocusedAsync();
            await Assertions.Expect(trace).ToHaveAccessibleDescriptionAsync(new Regex(@"\b0\b"));

            await page.Keyboard.PressAsync("Space");
            await Assertions.Expect(trace).Not.ToBeCheckedAsync();
            await Assertions.Expect(trace).ToBeFocusedAsync();
            await Assertions.Expect(levelHeader).ToHaveAccessibleNameAsync($"{StructuredLogs.StructuredLogsLevelColumnHeader} ({Resources.Resources.ResourcesFiltered})");

            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(filter).ToBeHiddenAsync();
            await Assertions.Expect(levelHeader).ToBeFocusedAsync();
        });
    }
}
