// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Bunit;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class ChartFiltersTests : DashboardTestContext
{
    [Fact]
    public void AreAllValuesSelected_SetFalse_ClearsOnlyWhenAllValuesAreStored()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues(dimensionFilter.Values);

        Assert.True(dimensionFilter.AreAllValuesSelected);

        dimensionFilter.AreAllValuesSelected = false;

        Assert.Empty(dimensionFilter.SelectedValues);
    }

    [Fact]
    public void AreAllValuesSelected_SetFalse_DoesNotClearWhenPartiallySelected()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        Assert.Null(dimensionFilter.AreAllValuesSelected);

        dimensionFilter.AreAllValuesSelected = false;

        Assert.Single(dimensionFilter.SelectedValues);
        Assert.Equal("GET", dimensionFilter.SelectedValues.First().Value);
    }

    [Fact]
    public void AreAllValuesSelected_SetTrue_SelectsAllValues()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        dimensionFilter.AreAllValuesSelected = true;

        Assert.Equal(dimensionFilter.Values.Count, dimensionFilter.SelectedValues.Count);
        Assert.True(dimensionFilter.AreAllValuesSelected);
    }

    [Fact]
    public void OnTagSelectionChanged_ReplacesSnapshotAndRemovesValue()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        var getValue = new DimensionValueViewModel { Text = "GET", Value = "GET", };
        var postValue = new DimensionValueViewModel { Text = "POST", Value = "POST", };
        dimensionFilter.Values.Add(getValue);
        dimensionFilter.Values.Add(postValue);
        dimensionFilter.SetSelectedValues([getValue, postValue]);
        var selectedValuesSnapshot = dimensionFilter.SelectedValues;

        dimensionFilter.OnTagSelectionChanged(getValue, isChecked: false);

        Assert.Single(dimensionFilter.SelectedValues);
        Assert.Contains(postValue, dimensionFilter.SelectedValues);
        Assert.True(selectedValuesSnapshot.SetEquals([getValue, postValue]));
    }

    [Fact]
    public void ToggleFilters_ShowsRowCountAndPreservesSelectedValues()
    {
        SetupChartFilters();
        var methodFilter = CreateDimensionFilter();
        methodFilter.SetSelectedValues([methodFilter.Values.Single(v => v.Text == "GET")]);
        var statusFilter = new DimensionFilterViewModel { Name = "http.status_code" };
        statusFilter.Values.Add(new DimensionValueViewModel { Text = "200", Value = "200" });
        var cut = RenderChartFilters(methodFilter);
        cut.Render(builder => builder.Add(p => p.DimensionFilters, [methodFilter, statusFilter]));

        var toggle = cut.Find(".metrics-filters-heading button");
        var grid = $"#{toggle.GetAttribute("aria-controls")} .metrics-dimension-grid";
        Assert.Equal("true", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("2", toggle.QuerySelector(".aspire-count-badge")?.TextContent);
        Assert.Equal(2, cut.FindAll($"{grid} .chart-filter-button").Count);

        cut.Find($"{grid} .chart-filter-button").Click();
        Assert.Equal("true", cut.Find("fluent-popover-b.chart-filter-popover[opened=true]").GetAttribute("opened"));
        toggle.Click();

        toggle = cut.Find(".metrics-filters-heading button");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("2", toggle.QuerySelector(".aspire-count-badge")?.TextContent);
        Assert.Empty(cut.FindAll(grid));

        toggle.Click();

        Assert.Equal("true", cut.Find(".metrics-filters-heading button").GetAttribute("aria-expanded"));
        Assert.Equal(2, cut.FindAll($"{grid} .chart-filter-button").Count);
        Assert.Equal("Filtered tags", cut.Find($"{grid} .chart-filter-button").GetAttribute("aria-label"));
        Assert.Equal("false", cut.Find($"{grid} .chart-filter-button").GetAttribute("aria-expanded"));
        Assert.Equal("GET", Assert.Single(methodFilter.SelectedValues).Text);
    }

    [Fact]
    public void Render_AllValuesSelected_ShowsAllState()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.AreAllValuesSelected = true;

        var cut = RenderChartFilters(dimensionFilter);

        Assert.DoesNotContain("(None)", cut.Markup);
        Assert.Single(cut.FindAll(".chart-filter-button-container"));
        Assert.Contains("aria-label=\"All tags\"", cut.Markup);
        cut.Find(".chart-filter-button").Click();
        Assert.True(cut.Find(".filter-popover-reset").HasAttribute("disabled"));
        Assert.All(cut.FindAll(".filter-options fluent-field"), field => Assert.Contains("aspire-checkbox", field.ClassList));
        Assert.Equal("0", cut.Find(".dimension-overflow").GetAttribute("threshold"));
        var overflowItems = cut.FindAll(".dimension-overflow > div:not(.fluent-overflow-more)");
        Assert.Equal("ellipsis", overflowItems[0].GetAttribute("behavior"));
        Assert.Contains("dimension-overflow-ellipsis", overflowItems[0].ClassList);
        Assert.All(overflowItems.Skip(1), item => Assert.Null(item.GetAttribute("behavior")));
        Assert.All(overflowItems.Skip(1), item => Assert.DoesNotContain("dimension-overflow-ellipsis", item.ClassList));
    }

    [Fact]
    public void Render_MoreThanMaxTags_RendersBoundedPayloadAndHighlightsSelectedOverflow()
    {
        SetupChartFilters();
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.status_code" };
        for (var i = 0; i < 30; i++)
        {
            dimensionFilter.Values.Add(new DimensionValueViewModel { Text = i.ToString(), Value = i.ToString() });
        }
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[25]]);

        var cut = RenderChartFilters(dimensionFilter);

        var overflow = cut.Find(".dimension-overflow");
        var overflowItems = cut.FindAll(".dimension-overflow > div:not(.fluent-overflow-more)");
        var moreButton = cut.Find(".dimension-overflow .fluent-overflow-more .filter-value-tag");
        Assert.Equal("10", overflow.GetAttribute("pre-overflow-count"));
        Assert.Equal(20, overflowItems.Count);
        Assert.Equal("+10", moreButton.TextContent.Trim());
        Assert.Contains("included-in-filters", moreButton.ClassList);
    }

    [Fact]
    public void Click_FilterValueOverflow_OpensPopover()
    {
        SetupChartFilters();
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.status_code" };
        for (var i = 0; i < 30; i++)
        {
            dimensionFilter.Values.Add(new DimensionValueViewModel { Text = i.ToString(), Value = i.ToString() });
        }
        var cut = RenderChartFilters(dimensionFilter);

        cut.Find(".dimension-overflow .fluent-overflow-more .filter-value-tag").Click();

        Assert.Equal("true", cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("opened"));
    }

    [Fact]
    public void Render_PartiallySelectedValues_ShowsIndeterminateAllCheckbox()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        var cut = RenderChartFilters(dimensionFilter);
        cut.Find(".chart-filter-button").Click();
        var allCheckbox = cut.FindComponents<FluentCheckbox>()[0].Instance;

        Assert.False(allCheckbox.Value);
        Assert.Null(allCheckbox.CheckState);
    }

    [Fact]
    public async Task SelectionChanged_HighlightsFilterButtonUntilAllValuesSelected()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.AreAllValuesSelected = true;
        var cut = RenderChartFilters(dimensionFilter);
        cut.Find(".chart-filter-button").Click();
        var popover = cut.FindComponent<ChartFilterPopover>();
        var buttonId = cut.Find(".chart-filter-button").Id;
        var checkboxes = popover.FindComponents<FluentCheckbox>();

        AssertButtonAppearance(highlighted: false);

        await cut.InvokeAsync(() => checkboxes[1].Instance.ValueChanged.InvokeAsync(false));
        AssertButtonAppearance(highlighted: true);

        await cut.Find(".filter-popover-reset").ClickAsync(new MouseEventArgs());
        AssertButtonAppearance(highlighted: false);

        await cut.InvokeAsync(() => checkboxes[0].Instance.CheckStateChanged.InvokeAsync(false));
        AssertButtonAppearance(highlighted: true);

        await cut.InvokeAsync(() => checkboxes[0].Instance.CheckStateChanged.InvokeAsync(true));
        AssertButtonAppearance(highlighted: false);
        await cut.Find(".filter-popover-done").ClickAsync(new MouseEventArgs());
        Assert.Equal("false", cut.Find(".chart-filter-button").GetAttribute("aria-expanded"));

        void AssertButtonAppearance(bool highlighted)
        {
            cut.WaitForAssertion(() =>
            {
                var button = cut.Find(".chart-filter-button");
                Assert.Equal(buttonId, button.Id);
                Assert.Equal(highlighted ? "primary" : "transparent", button.GetAttribute("appearance"));
                Assert.Equal(highlighted ? "Filtered tags" : "All tags", button.GetAttribute("aria-label"));
                var icon = cut.FindComponents<FluentIcon<Microsoft.FluentUI.AspNetCore.Components.Icons.Regular.Size16.Filter>>()[0].Instance;
                Assert.Equal(Color.Custom, icon.Color);
                Assert.Equal(highlighted ? "currentColor" : "var(--colorBrandForeground1)", icon.CustomColor);
            });
        }
    }

    [Fact]
    public void Click_FilterButton_KeepsStableAnchorAndFocusesOptionsOnEachOpen()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        var cut = RenderChartFilters(dimensionFilter);
        var button = cut.Find(".chart-filter-button");
        var buttonId = button.Id;

        button.Click();

        Assert.Equal(buttonId, cut.Find(".chart-filter-button").Id);
        var popover = cut.Find("fluent-popover-b");
        Assert.Equal(buttonId, popover.GetAttribute("anchor-id"));
        Assert.Equal("true", popover.GetAttribute("opened"));
        Assert.Contains("chart-filter-popover", popover.ClassList);

        var allCheckboxId = cut.Find(".filter-options fluent-checkbox").Id;
        Assert.Equal(allCheckboxId, Assert.Single(JSInterop.Invocations["focusElement"]).Arguments.Single());

        cut.Find(".chart-filter-button").Click();
        Assert.Equal("false", cut.Find("fluent-popover-b").GetAttribute("opened"));
        Assert.Single(JSInterop.Invocations["focusElement"]);

        cut.Find(".chart-filter-button").Click();
        Assert.Equal([allCheckboxId, allCheckboxId], JSInterop.Invocations["focusElement"].Select(invocation => Assert.IsType<string>(invocation.Arguments.Single())));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosePopover_EscapeOrOk_ReturnsFocusToFilterButton(bool useEscape)
    {
        SetupChartFilters();
        var cut = RenderChartFilters(CreateDimensionFilter());
        await cut.Find(".chart-filter-button").ClickAsync(new MouseEventArgs());

        if (useEscape)
        {
            await cut.Find(".filter-popover-content").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        }
        else
        {
            await cut.Find(".filter-popover-done").ClickAsync(new MouseEventArgs());
        }

        Assert.Empty(cut.FindAll(".filter-popover-content"));
        Assert.Equal(cut.Find(".chart-filter-button").Id, JSInterop.Invocations["focusElement"][^1].Arguments.Single());
    }

    [Theory]
    [InlineData(OtlpInstrumentType.Gauge, "By", "0 bytes", "4.235 bytes")]
    [InlineData(OtlpInstrumentType.Gauge, "1", "0", "4.235")]
    [InlineData(OtlpInstrumentType.Histogram, "ms", "0", "4")]
    public void Render_BadgeValues_FormatsUnitsWithoutChangingMissingValues(
        OtlpInstrumentType type, string unit, string expectedZero, string expectedTotal)
    {
        SetupChartFilters();
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "PUT", Value = "PUT" });
        var value = type == OtlpInstrumentType.Histogram ? 1 : 1.23456;
        var values = new (string? Tag, double Value)[] { ("GET", 0), ("PUT", value), ("PUT", 3) }.ToLookup(row => row.Tag, row => row.Value);
        var cut = RenderChartFilters(dimensionFilter);
        cut.Render(builder => builder
            .Add(p => p.Instrument, CreateInstrument(type, unit))
            .Add(p => p.GetBadgeValuesAsync, (_, _) => Task.FromResult(values)));

        cut.Find(".chart-filter-button").Click();

        cut.WaitForAssertion(() => Assert.Equal([expectedZero, "\u2014", expectedTotal],
            cut.FindAll(".filter-count").Select(badge => badge.TextContent.Trim())));
    }

    [Theory]
    [InlineData("resource", false)]
    [InlineData("duration", false)]
    [InlineData("other-filter", true)]
    [InlineData("tag-values", true)]
    public async Task OpenFilter_InputChanges_ReloadsBadgesAndIgnoresSupersededLoad(string change, bool keepsValuesWhileLoading)
    {
        SetupChartFilters();
        var filter = CreateDimensionFilter();
        filter.AreAllValuesSelected = true;
        var otherFilter = new DimensionFilterViewModel { Name = "http.route" };
        otherFilter.Values.Add(new DimensionValueViewModel { Text = "/", Value = "/" });
        otherFilter.AreAllValuesSelected = true;
        var loads = Channel.CreateUnbounded<TaskCompletionSource<ILookup<string?, double>>>();
        var cut = RenderChartFilters(filter);
        cut.Render(builder => builder
            .Add(p => p.DimensionFilters, [filter, otherFilter])
            .Add(p => p.GetBadgeValuesAsync, (_, _) =>
            {
                var load = new TaskCompletionSource<ILookup<string?, double>>();
                Assert.True(loads.Writer.TryWrite(load));
                return load.Task;
            }));
        cut.FindAll(".chart-filter-button")[0].Click();
        (await loads.Reader.ReadAsync().DefaultTimeout()).SetResult(CreateBadgeValues(1));
        cut.WaitForAssertion(() => AssertBadges("1", "1"));

        // Choosing this filter's own values doesn't change what its badges count.
        await cut.InvokeAsync(() => cut.FindComponents<FluentCheckbox>()[1].Instance.ValueChanged.InvokeAsync(false));
        Assert.False(loads.Reader.TryPeek(out _));

        ApplyChange(1);
        var superseded = await loads.Reader.ReadAsync().DefaultTimeout();
        if (keepsValuesWhileLoading)
        {
            AssertBadges("1", "1");
        }
        else
        {
            AssertBadges();
        }

        ApplyChange(2);
        var latest = await loads.Reader.ReadAsync().DefaultTimeout();
        latest.SetResult(CreateBadgeValues(3));
        cut.WaitForAssertion(() => AssertBadges("3", "3"));
        await cut.InvokeAsync(() => superseded.SetResult(CreateBadgeValues(2)));
        AssertBadges("3", "3");

        void AssertBadges(params string[] expected) =>
            Assert.Equal(expected, cut.FindAll(".filter-count").Select(badge => badge.TextContent.Trim()));

        void ApplyChange(int version)
        {
            cut.Render(builder =>
            {
                switch (change)
                {
                    case "resource":
                        builder.Add(p => p.ResourceKey, new ResourceKey($"resource{version}", null));
                        break;
                    case "duration":
                        builder.Add(p => p.Duration, TimeSpan.FromMinutes(5 + version));
                        break;
                    case "other-filter":
                        otherFilter.AreAllValuesSelected = version % 2 == 0;
                        break;
                    case "tag-values":
                        builder.Add(p => p.DimensionFilters, [CreateDimensionFilter(), otherFilter]);
                        break;
                }
            });
        }
    }

    [Fact]
    public async Task OpenFilter_RefreshesBadgesOnlyWhileOpenAndNotPaused()
    {
        SetupChartFilters();
        var timers = new FakeTimeProvider();
        Services.AddSingleton<TimeProvider>(timers);
        var pauseManager = Services.GetRequiredService<PauseManager>();
        var loadCount = 0;
        var cut = RenderChartFilters(CreateDimensionFilter());
        cut.Render(builder => builder.Add(p => p.GetBadgeValuesAsync, (_, _) => Task.FromResult(CreateBadgeValues(++loadCount))));

        cut.Find(".chart-filter-button").Click();
        AssertBadge("1");
        await AdvanceAsync();
        AssertBadge("2");

        pauseManager.SetMetricsPaused(true);
        await AdvanceAsync();
        AssertBadge("2");
        pauseManager.SetMetricsPaused(false);
        await AdvanceAsync();
        AssertBadge("3");

        cut.Find(".chart-filter-button").Click();
        await AdvanceAsync();
        Assert.Equal(3, loadCount);

        void AssertBadge(string expected) => cut.WaitForAssertion(() => Assert.Equal(expected, cut.FindAll(".filter-count")[0].TextContent.Trim()));

        // Advancing on the renderer runs the refresh there, so it has finished when this returns.
        Task AdvanceAsync() => cut.InvokeAsync(() => timers.Advance(ChartContainer.s_dataFetchInterval));
    }

    [Fact]
    public void Render_NamesWithSameSanitizedId_HaveDistinctPopoverAnchors()
    {
        SetupChartFilters();
        var firstFilter = new DimensionFilterViewModel { Name = "foo.bar" };
        var secondFilter = new DimensionFilterViewModel { Name = "foo/bar" };
        var cut = RenderChartFilters(firstFilter);
        cut.Render(builder => builder.Add(component => component.DimensionFilters, [firstFilter, secondFilter]));

        var buttons = cut.FindAll(".chart-filter-button");
        var popovers = cut.FindAll("fluent-popover-b.chart-filter-popover");

        Assert.Equal(2, buttons.Count);
        Assert.Equal(2, popovers.Count);
        Assert.NotEqual(buttons[0].Id, buttons[1].Id);
        Assert.StartsWith("typeFilterButton-foo_bar-", buttons[0].Id);
        Assert.StartsWith("typeFilterButton-foo_bar-", buttons[1].Id);
        Assert.Equal(buttons[0].Id, popovers[0].GetAttribute("anchor-id"));
        Assert.Equal(buttons[1].Id, popovers[1].GetAttribute("anchor-id"));

        buttons[1].Click();

        Assert.Equal("false", cut.FindAll("fluent-popover-b.chart-filter-popover")[0].GetAttribute("opened"));
        Assert.Equal("true", cut.FindAll("fluent-popover-b.chart-filter-popover")[1].GetAttribute("opened"));
        Assert.Equal(buttons[0].Id, cut.FindAll(".chart-filter-button")[0].Id);
        Assert.Equal(buttons[1].Id, cut.FindAll(".chart-filter-button")[1].Id);
    }

    [Fact]
    public void ReplaceFilterSnapshot_KeepsOpenPopoverMounted()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        var cut = RenderChartFilters(dimensionFilter);
        var buttonId = cut.Find(".chart-filter-button").Id;
        var popover = cut.FindComponent<ChartFilterPopover>().Instance;
        cut.Find(".chart-filter-button").Click();

        var updatedFilter = CreateDimensionFilter();
        updatedFilter.Values.Add(new DimensionValueViewModel { Text = "PUT", Value = "PUT", });
        updatedFilter.SetSelectedValues(updatedFilter.Values);
        cut.Render(builder => builder.Add(component => component.DimensionFilters, [updatedFilter]));

        Assert.Same(popover, cut.FindComponent<ChartFilterPopover>().Instance);
        Assert.Same(updatedFilter, popover.Filter);
        Assert.Equal(buttonId, cut.Find(".chart-filter-button").Id);
        Assert.Equal(buttonId, cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("anchor-id"));
        Assert.Equal("true", cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("opened"));
        Assert.Equal(4, cut.FindAll(".filter-options fluent-field").Count);
    }

    [Fact]
    public void Render_FilterValueTags_UseNativeButtons()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);

        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        Assert.Equal("BUTTON", getTag.TagName);
        Assert.Equal("button", getTag.GetAttribute("type"));
    }

    [Fact]
    public void Click_FilterValueTag_SelectsOnlyClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs());

        var selectedValue = Assert.Single(dimensionFilter.SelectedValues);
        Assert.Equal("GET", selectedValue.Text);
    }

    [Fact]
    public void ShiftClick_UnselectedFilterValueTag_AddsClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs { ShiftKey = true });

        Assert.Equal(["GET", "POST"], dimensionFilter.SelectedValues.Select(v => v.Text).Order());
    }

    [Fact]
    public void ShiftClick_SelectedFilterValueTag_RemovesClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues(dimensionFilter.Values);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs { ShiftKey = true });

        var selectedValue = Assert.Single(dimensionFilter.SelectedValues);
        Assert.Equal("POST", selectedValue.Text);
    }

    [Fact]
    public void GetOrderedValues_NumericValues_OrdersNumerically()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.status_code" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "200", Value = "200", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "404", Value = "404", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "50", Value = "50", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "1000", Value = "1000", });

        var ordered = ChartFilterTags.GetOrderedValues(dimensionFilter.Values).Select(v => v.Text).ToList();

        Assert.Equal(["50", "200", "404", "1000"], ordered);
    }

    [Fact]
    public void GetOrderedValues_TextValues_OrdersAlphabetically()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "DELETE", Value = "DELETE", });

        var ordered = ChartFilterTags.GetOrderedValues(dimensionFilter.Values).Select(v => v.Text).ToList();

        Assert.Equal(["DELETE", "GET", "POST"], ordered);
    }

    private IRenderedComponent<ChartFilters> RenderChartFilters(
        DimensionFilterViewModel dimensionFilter,
        Action<DimensionFilterViewModel>? onDimensionValuesChanged = null)
    {
        return Render<ChartFilters>(builder =>
        {
            builder.Add(p => p.Instrument, CreateInstrument(OtlpInstrumentType.Sum, string.Empty));
            builder.Add(p => p.ResourceKey, new ResourceKey("resource", null));
            builder.Add(p => p.Duration, TimeSpan.FromMinutes(5));
            builder.Add(p => p.DimensionFilters, [dimensionFilter]);
            builder.Add(p => p.GetBadgeValuesAsync, (_, _) => Task.FromResult(Enumerable.Empty<double>().ToLookup(_ => (string?)null)));
            if (onDimensionValuesChanged is not null)
            {
                builder.Add(p => p.OnDimensionValuesChanged, EventCallback.Factory.Create(this, onDimensionValuesChanged));
            }
        });
    }

    private static OtlpInstrumentSummary CreateInstrument(OtlpInstrumentType type, string unit)
    {
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        return new OtlpInstrumentSummary
        {
            Name = "test",
            Unit = unit,
            Description = string.Empty,
            Parent = new OtlpScope("test-meter", string.Empty, []),
            Type = type,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
    }

    private void SetupChartFilters()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        FluentUISetupHelpers.SetupFluentCheckbox(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
    }

    private static ILookup<string?, double> CreateBadgeValues(double value) =>
        new[] { "GET", "POST" }.ToLookup(tag => (string?)tag, _ => value);

    private static DimensionFilterViewModel CreateDimensionFilter()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });

        return dimensionFilter;
    }

}
