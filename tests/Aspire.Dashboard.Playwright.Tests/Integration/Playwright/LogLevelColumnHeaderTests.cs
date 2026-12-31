// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using OpenTelemetry.Proto.Logs.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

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

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task LevelSelect_ShowsCustomAndSelectingPresetReplacesColumnFilter()
    {
        await RunTestAsync(async page =>
        {
            await page.GotoAsync("/structuredlogs").DefaultTimeout();
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "TestResource", Exact = true })).ToBeVisibleAsync();
            await page.EvaluateAsync("() => Promise.all(['fluent-button', 'fluent-dropdown'].map(name => customElements.whenDefined(name)))");

            var levelSelect = page.Locator("fluent-dropdown[id^='log-level-select-']");
            var levelSelectText = levelSelect.GetByRole(AriaRole.Combobox);
            await Assertions.Expect(levelSelectText).ToHaveTextAsync(ControlsStrings.LabelAll);

            var levelHeader = page.Locator("thead").GetByRole(AriaRole.Button).Filter(new() { HasText = StructuredLogs.StructuredLogsLevelColumnHeader });
            var filter = page.GetByRole(AriaRole.Group, new() { Name = StructuredLogs.StructuredLogsLevelColumnHeader, Exact = true });
            await levelHeader.ClickAsync();
            foreach (var level in new[] { nameof(LogLevel.Warning), nameof(LogLevel.Error) })
            {
                var checkbox = filter.GetByRole(AriaRole.Checkbox, new() { Name = level, Exact = true });
                await checkbox.ClickAsync();
                await Assertions.Expect(checkbox).Not.ToBeCheckedAsync();
            }
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(filter).ToBeHiddenAsync();
            await Assertions.Expect(levelSelectText).ToHaveTextAsync(ControlsStrings.LabelCustom);

            await levelSelect.ClickAsync();
            await levelSelect.Locator("fluent-option[text='Warning']").ClickAsync();

            // The (Custom) option is removed while the select changes value. The select must keep the chosen preset.
            await Assertions.Expect(levelSelect.Locator("fluent-option")).ToHaveCountAsync(7);
            await Assertions.Expect(levelSelectText).ToHaveTextAsync(nameof(LogLevel.Warning));
            var selectedOptions = await levelSelect.Locator("fluent-option")
                .EvaluateAllAsync<string[]>("options => options.filter(option => option.selected).map(option => option.textContent.trim())");
            Assert.Equal([nameof(LogLevel.Warning)], selectedOptions);
            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/structuredlogs\?logLevel=warning$"));

            await levelHeader.ClickAsync();
            foreach (var (level, isChecked) in new[] { (nameof(LogLevel.Information), false), (nameof(LogLevel.Warning), true), (nameof(LogLevel.Error), true), (nameof(LogLevel.Critical), true) })
            {
                await Assertions.Expect(filter.GetByRole(AriaRole.Checkbox, new() { Name = level, Exact = true })).ToBeCheckedAsync(new() { Checked = isChecked });
            }
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task LogLevelFilter_BackAndForward_RestoresLogRows()
    {
        var writer = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var resource = new ResourceKey("filter-history", "test");
        var now = DateTime.UtcNow;
        await writer.AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = CreateResource(resource.Name, resource.InstanceId),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords =
                        {
                            CreateLogRecord(time: now.AddSeconds(-1), message: "History test: Warning", severity: SeverityNumber.Warn),
                            CreateLogRecord(time: now, message: "History test: Error", severity: SeverityNumber.Error)
                        }
                    }
                }
            }
        ]);

        try
        {
            await RunTestAsync(async page =>
            {
                var presetUrl = new Regex(@"/structuredlogs\?logLevel=warning$");
                var customUrl = new Regex(@"/structuredlogs\?logLevel=warning&filters=");
                await page.GotoAsync("/structuredlogs?logLevel=warning").DefaultTimeout();
                var messages = page.Locator("tbody").GetByText(new Regex("^History test:"));
                await Assertions.Expect(messages).ToHaveTextAsync(["History test: Warning", "History test: Error"]);
                await page.EvaluateAsync("() => customElements.whenDefined('fluent-button')");

                var levelHeader = page.Locator("thead").GetByRole(AriaRole.Button).Filter(new() { HasText = StructuredLogs.StructuredLogsLevelColumnHeader });
                await levelHeader.ClickAsync();
                var filter = page.GetByRole(AriaRole.Group, new() { Name = StructuredLogs.StructuredLogsLevelColumnHeader, Exact = true });
                var error = filter.GetByRole(AriaRole.Checkbox, new() { Name = nameof(LogLevel.Error), Exact = true });

                await error.ClickAsync();
                await Assertions.Expect(page).ToHaveURLAsync(customUrl);
                await Assertions.Expect(messages).ToHaveTextAsync(["History test: Warning"]);

                await error.ClickAsync();
                await Assertions.Expect(page).ToHaveURLAsync(presetUrl);
                await Assertions.Expect(messages).ToHaveTextAsync(["History test: Warning", "History test: Error"]);

                await page.GoBackAsync();
                await Assertions.Expect(page).ToHaveURLAsync(customUrl);
                await Assertions.Expect(messages).ToHaveTextAsync(["History test: Warning"]);

                await page.GoForwardAsync();
                await Assertions.Expect(page).ToHaveURLAsync(presetUrl);
                await Assertions.Expect(messages).ToHaveTextAsync(["History test: Warning", "History test: Error"]);
            });
        }
        finally
        {
            await writer.ClearStructuredLogsAsync(resource);
        }
    }
}
