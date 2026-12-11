// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class TracesLayoutTests : PlaywrightTestsBase<DashboardServerFixture>
{
    public TracesLayoutTests(DashboardServerFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Duration_UsesDeterminateProgressRings()
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var startTime = DateTime.UtcNow.AddSeconds(-2);

        // The dashboard attaches telemetry to an app resource when the telemetry's composite name,
        // "{service.name}-{service.instance.id}" or just service.name when there is no instance ID,
        // equals the resource's name (see ResourceKey.GetCompositeName). TestResource1 is named
        // "TestResource" with no replica suffix, so its telemetry must not have an instance ID.
        // With one, it becomes a separate telemetry source that only shares TestResource1's name,
        // and selecting "TestResource" resolves to the app resource, which then has no traces.
        var resource = CreateResource(name: MockDashboardClient.TestResource1.Name);
        resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = resource,
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace-1", spanId: "span-1", startTime: startTime, endTime: startTime.AddSeconds(1)),
                            CreateSpan(traceId: "trace-2", spanId: "span-2", startTime: startTime, endTime: startTime.AddSeconds(2))
                        }
                    }
                }
            }
        });

        await RunTestAsync(async page =>
        {
            await page.GotoAsync($"/traces/resource/{MockDashboardClient.TestResource1.Name}");

            var progressRings = page.Locator(".aspire-progress-ring.determinate.duration-ring");
            await Assertions.Expect(progressRings).ToHaveCountAsync(2);

            int[] values = [];
            var attributesAreValid = false;
            await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
            {
                values = await progressRings.EvaluateAllAsync<int[]>(
                    "elements => elements.map(element => Number(element.getAttribute('aria-valuenow')))");
                attributesAreValid = await progressRings.EvaluateAllAsync<bool>(
                    """
                    elements => elements.length === 2 && elements.every(element =>
                        element.getAttribute('aria-valuemin') === '0' &&
                        element.getAttribute('aria-valuemax') === '2000' &&
                        element.getBoundingClientRect().width === 20 &&
                        element.getBoundingClientRect().height === 20)
                    """);
                return values.Length == 2 && attributesAreValid;
            }, "The two determinate duration rings should remain rendered with valid dimensions and ARIA values.");

            Assert.Collection(
                values.Order(),
                value => Assert.Equal(1000, value),
                value => Assert.Equal(2000, value));
            Assert.True(attributesAreValid);
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetailHeader_IsAccessibleAndResponsive()
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        const string traceId = "trace-detail-header";
        const string spanName = "GET /orders/{id}";
        const string resourceName = "trace-detail-header-resource";
        var traceTitle = $"{resourceName}: {spanName}";
        var startTime = DateTime.UtcNow.AddSeconds(-2);
        var span = CreateSpan(traceId, "header-span", startTime, startTime.AddSeconds(1));
        span.Name = spanName;
        await repository.AddTracesAsync(new AddContext(),
        [
            new ResourceSpans
            {
                Resource = CreateResource(name: resourceName),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { span }
                    }
                }
            }
        ]);
        var traceUrl = Convert.ToHexString(Encoding.UTF8.GetBytes(traceId)).ToLowerInvariant();

        await RunTestAsync(async page =>
        {
            foreach (var (width, height) in new[] { (1440, 900), (1024, 768), (834, 1112), (390, 844) })
            {
                await page.SetViewportSizeAsync(width, height);
                await page.GotoAsync($"/traces/detail/{traceUrl}");

                var breadcrumb = page.Locator("nav.trace-breadcrumb");
                var traceLink = breadcrumb.Locator("a");
                var currentPage = breadcrumb.Locator("h1[aria-current='page']");
                await Assertions.Expect(breadcrumb).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator(".trace-breadcrumb-title")).ToHaveTextAsync(traceTitle);
                Assert.False(string.IsNullOrWhiteSpace(await breadcrumb.GetAttributeAsync("aria-label")));
                Assert.Equal("/traces", await traceLink.GetAttributeAsync("href"));
                await Assertions.Expect(currentPage).ToBeVisibleAsync();

                var horizontalBounds = await breadcrumb.EvaluateAsync<double[]>(
                    "element => [element.getBoundingClientRect().left, element.getBoundingClientRect().right]");
                Assert.True(horizontalBounds[0] >= 0);
                Assert.True(horizontalBounds[1] <= width);

                if (width == 1440)
                {
                    var filterBottom = await page.Locator(".trace-header-filters")
                        .EvaluateAsync<double>("element => element.getBoundingClientRect().bottom");
                    var detailsTop = await page.Locator(".trace-header-details")
                        .EvaluateAsync<double>("element => element.getBoundingClientRect().top");
                    Assert.True(detailsTop > filterBottom, "Trace metrics should appear below the filter row.");

                    await traceLink.FocusAsync();
                    await page.Keyboard.PressAsync("Shift+Tab");
                    await page.Keyboard.PressAsync("Tab");
                    Assert.True(await traceLink.EvaluateAsync<bool>("element => element.matches(':focus-visible')"));
                    Assert.Equal("2px", await traceLink.EvaluateAsync<string>("element => getComputedStyle(element).outlineWidth"));
                }
            }

            await page.Locator("nav.trace-breadcrumb a").ClickAsync();
            Assert.Equal("/traces", new Uri(page.Url).AbsolutePath);
            var traceRow = page.Locator("table.main-grid .fluent-data-grid-row").Filter(new() { HasText = traceTitle });
            await Assertions.Expect(traceRow).ToBeVisibleAsync();
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Spans_HidesResourcesThatDoNotFitBehindCount()
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var resourceNames = Enumerable.Range(1, 8).Select(i => $"resource-with-a-long-name-{i}").ToList();
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans("overflow-trace", resourceNames, firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1800, 900);
            await page.GotoAsync("/traces");
            // Other tests in this class add traces to the same dashboard, so find this trace's row by its resources.
            var tagLine = page.Locator("table.main-grid aspire-tag-overflow").Filter(new() { HasText = resourceNames[0] });
            await Assertions.Expect(tagLine).ToHaveCountAsync(1);

            var wide = await WaitForTagLineAsync(tagLine, state => state.Count is not null);
            AssertOverflowingTagLine(wide, resourceNames);

            // A narrower window narrows the column, so the line is measured again and hides more tags.
            await page.SetViewportSizeAsync(1000, 900);
            var narrow = await WaitForTagLineAsync(tagLine, state => state.Width < wide.Width - 1 && state.Count is not null && state.Hidden.Count(h => h) > wide.Hidden.Count(h => h));
            AssertOverflowingTagLine(narrow, resourceNames);
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Spans_RemeasuresWhenMoreResourcesJoinARenderedTrace()
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var resourceNames = Enumerable.Range(1, 8).Select(i => $"growing-trace-resource-{i}").ToList();
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans("growing-trace", resourceNames.Take(1), firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1800, 900);
            await page.GotoAsync("/traces");
            var tagLine = page.Locator("table.main-grid aspire-tag-overflow").Filter(new() { HasText = resourceNames[0] });
            await Assertions.Expect(tagLine).ToHaveCountAsync(1);
            var initial = await WaitForTagLineAsync(tagLine, state => state.Tags.Length == 1);
            Assert.Null(initial.Count);
            Assert.All(initial.Hidden, Assert.False);

            // Spans from more resources arrive while the trace's row is shown, at the same width. Its tags change, so
            // the line is measured again: the tags that no longer fit are hidden, counted and listed in the tooltip.
            await repository.AddTracesAsync(new AddContext(), CreateTraceSpans("growing-trace", resourceNames.Skip(1), firstSpan: 1));
            var grown = await WaitForTagLineAsync(tagLine, state => state.Tags.Length == resourceNames.Count && state.Count is not null);
            AssertOverflowingTagLine(grown, resourceNames);
        });
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1440, 900)]
    [InlineData(1024, 800)]
    [InlineData(769, 1024)]
    [InlineData(768, 1024)]
    [InlineData(390, 844)]
    [InlineData(320, 700)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetail_ColumnsRemainResizableAfterClosingSpanDetails(int width, int height)
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var traceId = $"resize-{width}";
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans(traceId, [$"resize-resource-{width}"], firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await NavigateToTraceAsync(page, traceId);

            var grid = page.Locator("table.trace-view-grid");
            var row = grid.GetByRole(AriaRole.Row).Filter(new() { HasText = "Test span. Id: span-0" });
            await Assertions.Expect(row).ToBeVisibleAsync();
            await AssertTimelineAlignmentAsync(grid, row, width > 768 ? 3 : 2);
            var nameHeader = grid.Locator("th[col-index='1']");
            await ResizeColumnAsync(page, nameHeader);
            var resizedWidth = await nameHeader.EvaluateAsync<double>("element => element.getBoundingClientRect().width");

            for (var i = 0; i < 2; i++)
            {
                await row.ClickAsync();
                await CloseSpanDetailsAsync(page);
                if (width is <= 768 or >= 1538)
                {
                    var widthAfterClose = await nameHeader.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
                    Assert.InRange(widthAfterClose, resizedWidth - 1, resizedWidth + 1);
                }
                await ResizeColumnAsync(page, nameHeader);
                resizedWidth = await nameHeader.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
            }

            if (width > 768)
            {
                await ResizeColumnAsync(page, grid.Locator("th[col-index='2']"));
            }
            var timelineHeader = grid.Locator($"th[col-index='{(width > 768 ? 3 : 2)}']");
            var timelineWidth = await timelineHeader.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
            // Drag inward when there is room to shrink; the last visible handle can be at the viewport's right edge.
            await ResizeColumnAsync(page, timelineHeader, timelineWidth > 140 ? -40 : 40);
            await AssertTimelineAlignmentAsync(grid, row, width > 768 ? 3 : 2);
        });
    }

    [Theory]
    [InlineData(320, 700)]
    [InlineData(390, 844)]
    [InlineData(1024, 800)]
    [InlineData(1920, 1080)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetail_ColumnsAreKeyboardResizableAfterClosingSpanDetails(int width, int height)
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var traceId = $"keyboard-resize-{width}";
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans(traceId, [$"keyboard-resource-{width}"], firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await NavigateToTraceAsync(page, traceId);

            var grid = page.Locator("table.trace-view-grid");
            var row = grid.GetByRole(AriaRole.Row).Filter(new() { HasText = "Test span. Id: span-0" });
            await Assertions.Expect(row).ToBeVisibleAsync();
            var nameHeader = grid.Locator("th[col-index='1']");
            var nameButton = nameHeader.GetByRole(AriaRole.Button, new() { Name = Resources.TraceDetail.TraceDetailNameHeader, Exact = true });
            await page.Locator("#traceDetailScrollContainer").FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(nameButton).ToBeFocusedAsync();
            Assert.True(await nameButton.EvaluateAsync<bool>("""
                button => button.matches(':focus-visible') &&
                    getComputedStyle(button).outlineStyle !== 'none' &&
                    parseFloat(getComputedStyle(button).outlineWidth) > 0
                """));

            await row.ClickAsync();
            if (width > 768)
            {
                await Assertions.Expect(page.Locator(".details-container").GetByRole(AriaRole.Searchbox)).ToBeFocusedAsync();
                await nameButton.FocusAsync();
                await ResizeColumnWithKeyboardAsync(page, nameHeader, Resources.TraceDetail.TraceDetailNameHeader);
            }
            await CloseSpanDetailsAsync(page);

            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(nameButton).ToBeFocusedAsync();
            await ResizeColumnWithKeyboardAsync(page, nameHeader, Resources.TraceDetail.TraceDetailNameHeader);
            var timelineHeader = grid.Locator($"th[col-index='{(width > 768 ? 3 : 2)}']");
            if (width > 768)
            {
                await page.Keyboard.PressAsync("Tab");
                await Assertions.Expect(grid.Locator("th[col-index='2'] [col-sort-button]")).ToBeFocusedAsync();
            }
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(timelineHeader.GetByRole(AriaRole.Button, new() { Name = Resources.TraceDetail.TraceDetailDurationHeader, Exact = true })).ToBeFocusedAsync();
            await ResizeColumnWithKeyboardAsync(page, timelineHeader, Resources.TraceDetail.TraceDetailDurationHeader);
            await AssertTimelineAlignmentAsync(grid, row, width > 768 ? 3 : 2);
        });
    }

    [Theory]
    [InlineData(320)]
    [InlineData(390)]
    [InlineData(1024)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetail_ColumnsAreTouchResizableAfterClosingSpanDetails(int width)
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var traceId = $"touch-resize-{width}";
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans(traceId, [$"touch-resource-{width}"], firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 900);
            var session = await page.Context.NewCDPSessionAsync(page);
            await session.SendAsync("Emulation.setTouchEmulationEnabled", new Dictionary<string, object> { ["enabled"] = true });
            Assert.True(await page.EvaluateAsync<bool>("() => matchMedia('(any-pointer: coarse)').matches"));
            await NavigateToTraceAsync(page, traceId);

            var grid = page.Locator("table.trace-view-grid");
            var row = grid.GetByRole(AriaRole.Row).Filter(new() { HasText = "Test span. Id: span-0" });
            await Assertions.Expect(row).ToBeVisibleAsync();
            await row.ClickAsync();
            await CloseSpanDetailsAsync(page);

            var header = grid.Locator("th[col-index='1']");
            var handle = header.Locator("[actual-resize-handle]");
            await Assertions.Expect(handle).ToHaveCountAsync(1);
            var box = await handle.BoundingBoxAsync();
            Assert.NotNull(box);
            var targetSize = await handle.EvaluateAsync<double[]>(
                "element => { const style = getComputedStyle(element, '::before'); return [parseFloat(style.width), parseFloat(style.height)]; }");
            Assert.True(targetSize is [>= 24, >= 24], "The touch resize target should be at least 24 by 24 CSS pixels.");
            var initialWidth = await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
            var x = box.X + box.Width - 12;
            var y = box.Y + 12;
            Assert.True(await handle.EvaluateAsync<bool>("""
                element => {
                    const box = element.getBoundingClientRect();
                    return document.elementFromPoint(box.right - 12, box.top + 12) === element;
                }
                """));
            Assert.False(await row.EvaluateAsync<bool>("""
                row => {
                    const handle = row.closest('table').querySelector("th[col-index='1'] [actual-resize-handle]");
                    const handleBox = handle.getBoundingClientRect();
                    const rowBox = row.getBoundingClientRect();
                    return !!document.elementFromPoint(handleBox.right - 12, rowBox.y + rowBox.height / 2)
                        ?.closest('[actual-resize-handle]');
                }
                """));
            await session.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
            {
                ["type"] = "touchStart",
                ["touchPoints"] = new[] { new { x, y } }
            });
            for (var delta = 10; delta <= 40; delta += 10)
            {
                await session.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
                {
                    ["type"] = "touchMove",
                    ["touchPoints"] = new[] { new { x = x + delta, y } }
                });
                await page.EvaluateAsync("() => new Promise(requestAnimationFrame)");
            }
            await session.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
            {
                ["type"] = "touchEnd",
                ["touchPoints"] = Array.Empty<object>()
            });
            await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
                await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width") > initialWidth + 20,
                "Dragging the column handle with touch should change its width.");
            await session.DetachAsync();
        });
    }

    [Theory]
    [InlineData(1920, 390)]
    [InlineData(390, 1920)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetail_ColumnsRemainResizableAfterViewportChangesWithDetailsOpen(int initialWidth, int finalWidth)
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var traceId = $"resize-transition-{initialWidth}";
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans(traceId, [$"resize-transition-resource-{initialWidth}"], firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(initialWidth, 900);
            await NavigateToTraceAsync(page, traceId);

            var grid = page.Locator("table.trace-view-grid");
            var row = grid.GetByRole(AriaRole.Row).Filter(new() { HasText = "Test span. Id: span-0" });
            await Assertions.Expect(row).ToBeVisibleAsync();
            await row.ClickAsync();
            await Assertions.Expect(page.Locator(".details-container")).ToBeVisibleAsync();
            await page.SetViewportSizeAsync(finalWidth, 900);
            if (finalWidth > 768)
            {
                await Assertions.Expect(page.Locator(".summary-container")).ToBeVisibleAsync();
            }
            else
            {
                await Assertions.Expect(page.Locator(".summary-container")).ToBeHiddenAsync();
            }
            await CloseSpanDetailsAsync(page);

            await Assertions.Expect(grid.Locator($"th[col-index='{(finalWidth > 768 ? 3 : 2)}'] .ticks > .tick")).ToHaveCountAsync(5);
            await ResizeColumnAsync(page, grid.Locator("th[col-index='1']"));
        });
    }

    [Theory]
    [InlineData(320, false)]
    [InlineData(390, false)]
    [InlineData(1024, false)]
    [InlineData(1920, false)]
    [InlineData(1920, true)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TraceDetail_ResizeControlsHaveNoBlockingWcagViolations(int width, bool dark)
    {
        var repository = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var traceId = $"resize-accessibility-{width}-{dark}";
        await repository.AddTracesAsync(new AddContext(), CreateTraceSpans(traceId, [$"resize-accessibility-resource-{width}-{dark}"], firstSpan: 0));

        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 900);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.Context.AddCookiesAsync([new Cookie
            {
                Name = "currentTheme",
                Value = dark ? "Dark" : "Light",
                Url = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress()
            }]);
            await NavigateToTraceAsync(page, traceId);
            await Assertions.Expect(page.Locator($"html[data-theme='{(dark ? "dark" : "light")}']")).ToBeAttachedAsync();
            var header = page.Locator("table.trace-view-grid th[col-index='1']");
            var button = header.GetByRole(AriaRole.Button, new() { Name = Resources.TraceDetail.TraceDetailNameHeader, Exact = true });
            await button.PressAsync("Enter");
            var menu = header.GetByRole(AriaRole.Menu, new() { Name = Resources.TraceDetail.TraceDetailNameHeader, Exact = true });
            await Assertions.Expect(menu).ToBeVisibleAsync();
            await menu.GetByRole(AriaRole.Menuitem, new() { Name = Resources.ControlsStrings.FluentDataGridHeaderCellResizeButtonText, Exact = true }).PressAsync("Enter");
            await Assertions.Expect(header.GetByRole(AriaRole.Button, new() { Name = Resources.ControlsStrings.FluentDataGridHeaderCellGrowAriaLabelText, Exact = true })).ToBeVisibleAsync();
            await page.EvaluateAsync("() => document.fonts.ready");
            await page.AddStyleTagAsync(new() { Content = "*, *::before, *::after { animation-duration: 0s !important; transition-duration: 0s !important; }" });
            await page.Mouse.MoveAsync(0, 0);
            await page.EvaluateAsync("() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");

            var result = await page.RunAxe(new AxeRunOptions
            {
                RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] }
            });
            var blocking = result.Violations.Where(v => v.Impact is "serious" or "critical").ToArray();
            Assert.True(blocking.Length == 0, string.Join(Environment.NewLine, blocking.Select(v =>
                $"{v.Id}: {v.Help}{Environment.NewLine}{string.Join(Environment.NewLine, v.Nodes.Select(n => n.Html))}")));
        });
    }

    private static async Task NavigateToTraceAsync(IPage page, string traceId)
    {
        var path = $"/traces/detail/{GetHexId(traceId)}";
        await page.GotoAsync(path);
        Assert.Equal(path, new Uri(page.Url).AbsolutePath);
    }

    private static async Task CloseSpanDetailsAsync(IPage page)
    {
        var details = page.Locator(".details-container");
        await Assertions.Expect(details).ToBeVisibleAsync();
        await details.GetByRole(AriaRole.Button, new() { Name = Resources.ControlsStrings.SummaryDetailsViewCloseView, Exact = true }).ClickAsync();
        await Assertions.Expect(details).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("#traceDetailScrollContainer")).ToBeFocusedAsync();
    }

    private static async Task ResizeColumnAsync(IPage page, ILocator header, int delta = 40)
    {
        var handle = header.Locator("[actual-resize-handle]");
        await Assertions.Expect(handle).ToHaveCountAsync(1);
        await handle.ScrollIntoViewIfNeededAsync();
        var box = await handle.BoundingBoxAsync();
        Assert.NotNull(box);
        var initialWidth = await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        var x = box.X + box.Width / 2;
        var y = box.Y + Math.Min(10, box.Height / 2);

        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x + delta, y, new() { Steps = 5 });
        await page.Mouse.UpAsync();

        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            var width = await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
            return delta > 0 ? width > initialWidth + 20 : width < initialWidth - 20;
        }, "Dragging the column handle should change its width.");
    }

    private static async Task ResizeColumnWithKeyboardAsync(IPage page, ILocator header, string title)
    {
        var button = header.GetByRole(AriaRole.Button, new() { Name = title, Exact = true });
        await button.PressAsync("Enter");
        var menu = header.GetByRole(AriaRole.Menu, new() { Name = title, Exact = true });
        await Assertions.Expect(menu).ToBeVisibleAsync();
        var resizeItem = menu.GetByRole(AriaRole.Menuitem, new() { Name = Resources.ControlsStrings.FluentDataGridHeaderCellResizeButtonText, Exact = true });
        await Assertions.Expect(resizeItem).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        var shrink = header.GetByRole(AriaRole.Button, new() { Name = Resources.ControlsStrings.FluentDataGridHeaderCellShrinkAriaLabelText, Exact = true });
        await Assertions.Expect(shrink).ToBeVisibleAsync();
        var grow = header.GetByRole(AriaRole.Button, new() { Name = Resources.ControlsStrings.FluentDataGridHeaderCellGrowAriaLabelText, Exact = true });
        for (var i = 0; i < 3 && !await grow.EvaluateAsync<bool>("element => element.matches(':focus')"); i++)
        {
            await page.Keyboard.PressAsync("Tab");
        }
        await Assertions.Expect(grow).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Shift+Tab");
        await Assertions.Expect(shrink).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(grow).ToBeFocusedAsync();
        var initialWidth = await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        await page.Keyboard.PressAsync("Enter");
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
            await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width") > initialWidth,
            "The keyboard-accessible resize control should increase the column width.");
        var grownWidth = await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        await page.Keyboard.PressAsync("Shift+Tab");
        await Assertions.Expect(shrink).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
            await header.EvaluateAsync<double>("element => element.getBoundingClientRect().width") < grownWidth,
            "The keyboard-accessible resize control should decrease the column width.");
        var url = page.Url;
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(grow).ToHaveCountAsync(0);
        await Assertions.Expect(menu).ToBeHiddenAsync();
        await Assertions.Expect(button).ToHaveAttributeAsync("aria-expanded", "false");
        Assert.Equal(url, page.Url);
        await Assertions.Expect(button).ToBeFocusedAsync();
        Assert.True(await button.EvaluateAsync<bool>("""
            button => button.matches(':focus-visible') &&
                getComputedStyle(button).outlineStyle !== 'none' &&
                parseFloat(getComputedStyle(button).outlineWidth) > 0
            """));
    }

    private static async Task AssertTimelineAlignmentAsync(ILocator grid, ILocator row, int columnIndex)
    {
        var headerTickElements = grid.Locator($"th[col-index='{columnIndex}'] .ticks > .tick");
        var rowTickElements = row.Locator($"td[col-index='{columnIndex}'] .ticks > .tick");
        await Assertions.Expect(headerTickElements).ToHaveCountAsync(5);
        await Assertions.Expect(rowTickElements).ToHaveCountAsync(5);
        var headerTicks = await headerTickElements
            .EvaluateAllAsync<double[]>("elements => elements.map(element => element.getBoundingClientRect().left)");
        var rowTicks = await rowTickElements
            .EvaluateAllAsync<double[]>("elements => elements.map(element => element.getBoundingClientRect().left)");
        Assert.Equal(5, headerTicks.Length);
        Assert.Equal(5, rowTicks.Length);
        for (var i = 0; i < headerTicks.Length; i++)
        {
            Assert.InRange(headerTicks[i] - rowTicks[i], -1, 1);
        }

        var labelsDoNotOverlap = await grid.Locator($"th[col-index='{columnIndex}'] .ticks .tick-label").EvaluateAllAsync<bool>(
            """
            labels => {
                const bounds = labels.map(label => {
                    const range = document.createRange();
                    range.selectNodeContents(label);
                    const text = range.getBoundingClientRect();
                    const box = label.getBoundingClientRect();
                    return { left: Math.max(text.left, box.left), right: Math.min(text.right, box.right) };
                });
                return bounds.every((bound, i) => i === 0 || bounds[i - 1].right <= bound.left + 1);
            }
            """);
        Assert.True(labelsDoNotOverlap, "The visible timeline labels should not overlap.");
    }

    // One span per resource, all in the trace. The first span is the root and the others are its children.
    private static RepeatedField<ResourceSpans> CreateTraceSpans(string traceId, IEnumerable<string> resourceNames, int firstSpan)
    {
        var startTime = DateTime.UtcNow.AddSeconds(-2);
        var resourceSpans = new RepeatedField<ResourceSpans>();
        resourceSpans.AddRange(resourceNames.Select((name, i) => new ResourceSpans
        {
            Resource = CreateResource(name: name, instanceId: name),
            ScopeSpans =
            {
                new ScopeSpans
                {
                    Scope = CreateScope(),
                    Spans =
                    {
                        CreateSpan(
                            traceId: traceId,
                            spanId: $"span-{firstSpan + i}",
                            parentSpanId: firstSpan + i == 0 ? null : "span-0",
                            startTime: startTime,
                            endTime: startTime.AddSeconds(1))
                    }
                }
            }
        }));
        return resourceSpans;
    }

    // Every tag stays in the DOM, so screen readers still read them. Only the trailing tags that don't fit are hidden,
    // and the "+N" tag counts them and lists them in its tooltip.
    private static void AssertOverflowingTagLine(TagLineState state, IEnumerable<string> resourceNames)
    {
        Assert.Equal(resourceNames.Select(name => $"{name} (1)").Order(), state.Tags.Order());
        var hiddenCount = state.Hidden.Count(hidden => hidden);
        Assert.InRange(hiddenCount, 1, state.Tags.Length);
        Assert.All(state.Hidden.Skip(state.Hidden.Length - hiddenCount), Assert.True);
        Assert.All(state.Hidden.Take(state.Hidden.Length - hiddenCount), Assert.False);
        Assert.Equal($"+{hiddenCount}", state.Count);
        Assert.Equal(string.Join("\n", state.Tags.Skip(state.Tags.Length - hiddenCount)), state.Tooltip);
        Assert.True(state.Fits, "The visible tags and the count should fit in the line.");
    }

    private static async Task<TagLineState> WaitForTagLineAsync(ILocator tagLine, Func<TagLineState, bool> isReady)
    {
        TagLineState? state = null;
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            state = await tagLine.EvaluateAsync<TagLineState>("""
                line => {
                    const more = line.querySelector(':scope > [data-tag-overflow-more]');
                    const tags = [...line.children].filter(child => child !== more);
                    const right = line.getBoundingClientRect().right;
                    const shown = [...tags.filter(tag => !tag.hasAttribute('data-tag-overflow-hidden')), ...(more.hasAttribute('data-count') ? [more] : [])];
                    return {
                        tags: tags.map(tag => tag.textContent.replace(/\s+/g, ' ').trim()),
                        hidden: tags.map(tag => tag.hasAttribute('data-tag-overflow-hidden')),
                        count: more.getAttribute('data-count'),
                        tooltip: more.getAttribute('data-tooltip'),
                        fits: shown.every(element => element.getBoundingClientRect().right <= right + 0.5),
                        width: line.getBoundingClientRect().width
                    };
                }
                """);
            return isReady(state);
        }, "The tag line should be measured for the current width.");

        return state!;
    }

    private sealed class TagLineState
    {
        public string[] Tags { get; set; } = [];

        public bool[] Hidden { get; set; } = [];

        public string? Count { get; set; }

        public string? Tooltip { get; set; }

        public bool Fits { get; set; }

        public double Width { get; set; }
    }
}
