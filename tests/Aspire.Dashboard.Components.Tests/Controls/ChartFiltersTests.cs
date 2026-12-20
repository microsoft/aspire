// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class ChartFiltersTests : DashboardTestContext
{
    [TestMethod]
    public void AreAllValuesSelected_SetFalse_ClearsOnlyWhenAllValuesAreStored()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues(dimensionFilter.Values);

        Assert.IsTrue(dimensionFilter.AreAllValuesSelected);

        dimensionFilter.AreAllValuesSelected = false;

        Assert.IsEmpty(dimensionFilter.SelectedValues);
    }

    [TestMethod]
    public void AreAllValuesSelected_SetFalse_DoesNotClearWhenPartiallySelected()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        Assert.IsNull(dimensionFilter.AreAllValuesSelected);

        dimensionFilter.AreAllValuesSelected = false;

        Assert.ContainsSingle(dimensionFilter.SelectedValues);
        Assert.AreEqual("GET", dimensionFilter.SelectedValues.First().Value);
    }

    [TestMethod]
    public void AreAllValuesSelected_SetTrue_SelectsAllValues()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        dimensionFilter.AreAllValuesSelected = true;

        Assert.AreEqual(dimensionFilter.Values.Count, dimensionFilter.SelectedValues.Count);
        Assert.IsTrue(dimensionFilter.AreAllValuesSelected);
    }

    [TestMethod]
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

        Assert.ContainsSingle(dimensionFilter.SelectedValues);
        Assert.Contains(postValue, dimensionFilter.SelectedValues);
        Assert.IsTrue(selectedValuesSnapshot.SetEquals([getValue, postValue]));
    }

    [TestMethod]
    public void Render_AllValuesSelected_ShowsAllState()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.AreAllValuesSelected = true;

        var cut = RenderChartFilters(dimensionFilter);

        Assert.DoesNotContain("(None)", cut.Markup);
        Assert.ContainsSingle(cut.FindAll(".chart-filter-button-container"));
        Assert.Contains("aria-label=\"All tags\"", cut.Markup);
        Assert.IsNotNull(cut.Find(".dimension-popup-container"));
        AssertEx.All(cut.FindAll(".dimension-popup fluent-field"), field => Assert.Contains("aspire-checkbox", field.ClassList));
        Assert.AreEqual("0", cut.Find(".dimension-overflow").GetAttribute("threshold"));
        var overflowItems = cut.FindAll(".dimension-overflow > div:not(.fluent-overflow-more)");
        Assert.AreEqual("ellipsis", overflowItems[0].GetAttribute("behavior"));
        Assert.Contains("dimension-overflow-ellipsis", overflowItems[0].ClassList);
        AssertEx.All(overflowItems.Skip(1), item => Assert.IsNull(item.GetAttribute("behavior")));
        AssertEx.All(overflowItems.Skip(1), item => Assert.DoesNotContain("dimension-overflow-ellipsis", item.ClassList));
    }

    [TestMethod]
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
        Assert.AreEqual("10", overflow.GetAttribute("pre-overflow-count"));
        Assert.AreEqual(20, overflowItems.Count);
        Assert.AreEqual("+10", moreButton.TextContent.Trim());
        Assert.Contains("included-in-filters", moreButton.ClassList);
    }

    [TestMethod]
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

        Assert.AreEqual("true", cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("opened"));
    }

    [TestMethod]
    public void Render_PartiallySelectedValues_ShowsIndeterminateAllCheckbox()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values[0]]);

        var cut = RenderChartFilters(dimensionFilter);
        var allCheckbox = cut.FindComponents<FluentCheckbox>()[0].Instance;

        Assert.IsFalse(allCheckbox.Value);
        Assert.IsNull(allCheckbox.CheckState);
    }

    [TestMethod]
    public async Task SelectionChanged_HighlightsFilterButtonUntilAllValuesSelected()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.AreAllValuesSelected = true;
        var cut = RenderChartFilters(dimensionFilter);
        var popover = cut.FindComponent<ChartFilterPopover>();
        var buttonId = cut.Find(".chart-filter-button").Id;
        var checkboxes = popover.FindComponents<FluentCheckbox>();

        AssertButtonAppearance(highlighted: false);

        await cut.InvokeAsync(() => checkboxes[1].Instance.ValueChanged.InvokeAsync(false));
        AssertButtonAppearance(highlighted: true);

        await cut.InvokeAsync(() => checkboxes[0].Instance.CheckStateChanged.InvokeAsync(true));
        AssertButtonAppearance(highlighted: false);

        await cut.InvokeAsync(() => checkboxes[0].Instance.CheckStateChanged.InvokeAsync(false));
        AssertButtonAppearance(highlighted: true);

        await cut.InvokeAsync(() => checkboxes[0].Instance.CheckStateChanged.InvokeAsync(true));
        AssertButtonAppearance(highlighted: false);

        void AssertButtonAppearance(bool highlighted)
        {
            cut.WaitForAssertion(() =>
            {
                var button = cut.Find(".chart-filter-button");
                Assert.AreSequenceEqual(buttonId, button.Id);
                Assert.AreEqual(highlighted ? "primary" : "transparent", button.GetAttribute("appearance"));
                Assert.AreEqual(highlighted ? "Filtered tags" : "All tags", button.GetAttribute("aria-label"));
                var icon = cut.FindComponent<FluentIcon<Microsoft.FluentUI.AspNetCore.Components.Icons.Regular.Size20.Filter>>().Instance;
                Assert.AreEqual(Color.Custom, icon.Color);
                Assert.AreEqual(highlighted ? "currentColor" : "var(--colorBrandForeground1)", icon.CustomColor);
            });
        }
    }

    [TestMethod]
    public void Click_FilterButton_KeepsStableAnchorAndOpensPopover()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        var cut = RenderChartFilters(dimensionFilter);
        var button = cut.Find(".chart-filter-button");
        var buttonId = button.Id;

        button.Click();

        Assert.AreSequenceEqual(buttonId, cut.Find(".chart-filter-button").Id);
        var popover = cut.Find("fluent-popover-b");
        Assert.AreSequenceEqual(buttonId, popover.GetAttribute("anchor-id"));
        Assert.AreEqual("true", popover.GetAttribute("opened"));
        Assert.Contains("chart-filter-popover", popover.ClassList);
    }

    [TestMethod]
    public void Render_NamesWithSameSanitizedId_HaveDistinctPopoverAnchors()
    {
        SetupChartFilters();
        var firstFilter = new DimensionFilterViewModel { Name = "foo.bar" };
        var secondFilter = new DimensionFilterViewModel { Name = "foo/bar" };
        var cut = RenderChartFilters(firstFilter);
        cut.Render(builder => builder.Add(component => component.DimensionFilters, [firstFilter, secondFilter]));

        var buttons = cut.FindAll(".chart-filter-button");
        var popovers = cut.FindAll("fluent-popover-b.chart-filter-popover");

        Assert.AreEqual(2, buttons.Count);
        Assert.AreEqual(2, popovers.Count);
        Assert.AreNotEqual(buttons[0].Id, buttons[1].Id);
        Assert.StartsWith("typeFilterButton-foo_bar-", buttons[0].Id);
        Assert.StartsWith("typeFilterButton-foo_bar-", buttons[1].Id);
        Assert.AreSequenceEqual(buttons[0].Id, popovers[0].GetAttribute("anchor-id"));
        Assert.AreSequenceEqual(buttons[1].Id, popovers[1].GetAttribute("anchor-id"));

        buttons[1].Click();

        Assert.AreEqual("false", cut.FindAll("fluent-popover-b.chart-filter-popover")[0].GetAttribute("opened"));
        Assert.AreEqual("true", cut.FindAll("fluent-popover-b.chart-filter-popover")[1].GetAttribute("opened"));
        Assert.AreSequenceEqual(buttons[0].Id, cut.FindAll(".chart-filter-button")[0].Id);
        Assert.AreSequenceEqual(buttons[1].Id, cut.FindAll(".chart-filter-button")[1].Id);
    }

    [TestMethod]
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

        Assert.AreSame(popover, cut.FindComponent<ChartFilterPopover>().Instance);
        Assert.AreSame(updatedFilter, popover.Filter);
        Assert.AreSequenceEqual(buttonId, cut.Find(".chart-filter-button").Id);
        Assert.AreSequenceEqual(buttonId, cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("anchor-id"));
        Assert.AreEqual("true", cut.Find("fluent-popover-b.chart-filter-popover").GetAttribute("opened"));
        Assert.AreEqual(4, cut.FindAll(".dimension-popup fluent-field").Count);
    }

    [TestMethod]
    public void Render_FilterValueTags_UseNativeButtons()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);

        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        Assert.AreEqual("BUTTON", getTag.TagName);
        Assert.AreEqual("button", getTag.GetAttribute("type"));
    }

    [TestMethod]
    public void Click_FilterValueTag_SelectsOnlyClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs());

        var selectedValue = Assert.ContainsSingle(dimensionFilter.SelectedValues);
        Assert.AreEqual("GET", selectedValue.Text);
    }

    [TestMethod]
    public void ShiftClick_UnselectedFilterValueTag_AddsClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues([dimensionFilter.Values.Single(v => v.Text == "POST")]);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs { ShiftKey = true });

        Assert.AreSequenceEqual(["GET", "POST"], dimensionFilter.SelectedValues.Select(v => v.Text).Order());
    }

    [TestMethod]
    public void ShiftClick_SelectedFilterValueTag_RemovesClickedValue()
    {
        SetupChartFilters();
        var dimensionFilter = CreateDimensionFilter();
        dimensionFilter.SetSelectedValues(dimensionFilter.Values);
        var cut = RenderChartFilters(dimensionFilter);
        var getTag = cut.FindAll(".filter-value-tag").Single(e => e.TextContent.Trim() == "GET");

        getTag.Click(new MouseEventArgs { ShiftKey = true });

        var selectedValue = Assert.ContainsSingle(dimensionFilter.SelectedValues);
        Assert.AreEqual("POST", selectedValue.Text);
    }

    [TestMethod]
    public void GetOrderedValues_NumericValues_OrdersNumerically()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.status_code" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "200", Value = "200", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "404", Value = "404", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "50", Value = "50", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "1000", Value = "1000", });

        var ordered = ChartFilterTags.GetOrderedValues(dimensionFilter.Values).Select(v => v.Text).ToList();

        Assert.AreSequenceEqual(["50", "200", "404", "1000"], ordered);
    }

    [TestMethod]
    public void GetOrderedValues_TextValues_OrdersAlphabetically()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "DELETE", Value = "DELETE", });

        var ordered = ChartFilterTags.GetOrderedValues(dimensionFilter.Values).Select(v => v.Text).ToList();

        Assert.AreSequenceEqual(["DELETE", "GET", "POST"], ordered);
    }

    [TestMethod]
    [DataRow(OtlpInstrumentType.Sum, true, true)]
    [DataRow(OtlpInstrumentType.Sum, false, false)]
    [DataRow(OtlpInstrumentType.Gauge, false, false)]
    public async Task Render_Counter_ShowsChangePerIntervalOption(OtlpInstrumentType instrumentType, bool isCounter, bool expectOption)
    {
        SetupChartFilters();
        bool? changedValue = null;

        var cut = Render<ChartFilters>(builder =>
        {
            builder.Add(p => p.InstrumentType, instrumentType);
            builder.Add(p => p.ShowCount, false);
            builder.Add(p => p.IsCounter, isCounter);
            builder.Add(p => p.ShowChangePerInterval, true);
            builder.Add(p => p.ShowChangePerIntervalChanged, EventCallback.Factory.Create<bool>(this, value => changedValue = value));
            builder.Add(p => p.DimensionFilters, []);
        });

        var switches = cut.FindComponents<FluentSwitch>().Where(s => s.Instance.Class?.Contains("counter-change-per-interval-switch") == true).ToList();
        if (!expectOption)
        {
            Assert.IsEmpty(switches);
            return;
        }

        var optionSwitch = Assert.ContainsSingle(switches);
        Assert.IsTrue(optionSwitch.Instance.Value);
        await cut.InvokeAsync(() => optionSwitch.Instance.ValueChanged.InvokeAsync(false));
        Assert.IsFalse(changedValue);
    }

    private IRenderedComponent<ChartFilters> RenderChartFilters(
        DimensionFilterViewModel dimensionFilter,
        Action<DimensionFilterViewModel>? onDimensionValuesChanged = null)
    {
        return Render<ChartFilters>(builder =>
        {
            builder.Add(p => p.InstrumentType, OtlpInstrumentType.Sum);
            builder.Add(p => p.ShowCount, false);
            builder.Add(p => p.IsCounter, false);
            builder.Add(p => p.ShowChangePerInterval, true);
            builder.Add(p => p.DimensionFilters, [dimensionFilter]);
            if (onDimensionValuesChanged is not null)
            {
                builder.Add(p => p.OnDimensionValuesChanged, EventCallback.Factory.Create(this, onDimensionValuesChanged));
            }
        });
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

    private static DimensionFilterViewModel CreateDimensionFilter()
    {
        var dimensionFilter = new DimensionFilterViewModel { Name = "http.method" };
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "GET", Value = "GET", });
        dimensionFilter.Values.Add(new DimensionValueViewModel { Text = "POST", Value = "POST", });

        return dimensionFilter;
    }

}
