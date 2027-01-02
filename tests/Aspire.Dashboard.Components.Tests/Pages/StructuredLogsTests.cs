// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Controls.Grid;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Logs.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public partial class StructuredLogsTests : DashboardTestContext
{
    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.ScrollPageCases), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Render_UsesLocalizedScrollToBottomLabel(string cultureName, bool legacy, bool scoped) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, () =>
        {
            SetupStructureLogsServices();
            DashboardLocalizationTestHelpers.AssertScrollToBottomLabel(this, typeof(StructuredLogs), "/structuredlogs", legacy, scoped);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(AspireDataType.StructuredLogs)]
    [InlineData(AspireDataType.Traces)]
    [InlineData(AspireDataType.Metrics)]
    public async Task EmptyState_HelpDisappearsAfterAnySignalAndStaysHiddenAfterClear(AspireDataType signal)
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var cut = Render<StructuredLogs>(parameters => parameters.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".telemetry-help-button")));
        Assert.Equal(Resources.StructuredLogs.StructuredLogsNoLogsFound, cut.Find(".telemetry-empty-content > div").TextContent.Trim());

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await TelemetryHelpSetupHelpers.AddSignalAsync(repository, signal);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".telemetry-help-button")));
        await repository.ClearStructuredLogsAsync();
        await repository.ClearTracesAsync();
        await repository.ClearMetricsAsync();

        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".telemetry-empty-content"));
            Assert.Empty(cut.FindAll(".telemetry-help-button"));
        });
    }

    [Fact]
    public async Task Render_ResourceInstanceHasDashes_AppKeyResolvedCorrectly()
    {
        // Arrange
        SetupStructureLogsServices();

        var telemetryRepository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await telemetryRepository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "TestApp", instanceId: "abc-def"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(name: "test-scope"),
                        LogRecords =
                        {
                            CreateLogRecord()
                        }
                    }
                }
            }
        });

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        var uri = navigationManager.ToAbsoluteUri(DashboardUrls.StructuredLogsUrl(resource: "TestApp"));
        navigationManager.NavigateTo(uri.OriginalString);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "TestApp");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        // Assert
        var viewModel = cut.Instance.ViewModel;

        Assert.NotNull(viewModel.ResourceKey);
        Assert.Equal("TestApp", viewModel.ResourceKey.Value.Name);
        Assert.Equal("abc-def", viewModel.ResourceKey.Value.InstanceId);
    }

    [Theory]
    [InlineData("error", LogLevel.Error, LogLevel.Critical)]
    [InlineData("warning", LogLevel.Warning, LogLevel.Error, LogLevel.Critical)]
    [InlineData(null, LogLevel.Warning, LogLevel.Error, LogLevel.Critical, LogLevel.None)]
    public async Task Render_LogLevelLink_ReturnsMatchingSeverities(string? logLevel, params LogLevel[] expected)
    {
        SetupStructureLogsServices();
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Unspecified);
        await AddLogAsync(repository, "api", SeverityNumber.Warn);
        await AddLogAsync(repository, "api", SeverityNumber.Error);
        await AddLogAsync(repository, "api", SeverityNumber.Fatal);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api", logLevel: logLevel));
        var cut = Render<StructuredLogs>(p => p.Add(p => p.ResourceName, "api").Add(p => p.ViewportInformation, viewport));
        var grid = cut.FindComponent<AspireFluentDataGrid<LogSummary>>();

        var result = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary>
        {
            StartIndex = 0,
            Count = 10
        }).AsTask());

        Assert.Equal(expected, result.Items.Select(item => item.Severity).Order());
    }

    [Fact]
    public async Task LogLevelHeader_ChangeAndResetCheckboxes_UpdatesFiltersAndUrl()
    {
        SetupStructureLogsServices();
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Unspecified);
        await AddLogAsync(repository, "api", SeverityNumber.Trace);
        await AddLogAsync(repository, "api", SeverityNumber.Info);
        await AddLogAsync(repository, "api", SeverityNumber.Error);
        await AddLogAsync(repository, "api", SeverityNumber.Fatal);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl("api", logLevel: "trace"));
        var cut = Render<StructuredLogs>(p => p.Add(p => p.ResourceName, "api").Add(p => p.ViewportInformation, viewport));

        var header = cut.FindComponent<LogLevelColumnHeader>();
        await header.Find("fluent-button").ClickAsync(new MouseEventArgs());

        // Leave Trace, Error and Critical checked. Checkboxes are (All) then each level in ascending order.
        foreach (var level in new[] { LogLevel.Debug, LogLevel.Information, LogLevel.Warning })
        {
            var checkbox = header.FindComponents<FluentCheckbox>()[(int)level + 1];
            await cut.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(false));
        }

        cut.WaitForAssertion(() =>
        {
            Assert.Null(cut.Instance.PageViewModel.SelectedLogLevel.Id);
            Assert.Equal(
                ["Debug", "Information", "Warning", "None"],
                cut.Instance.ViewModel.Filters.Select(filter => filter.Value));
            Assert.Equal(
                TelemetryFilterFormatter.SerializeFiltersToString(cut.Instance.ViewModel.Filters),
                GetFiltersQueryValue(navigationManager));
        });
        Assert.Equal([LogLevel.Trace, LogLevel.Error, LogLevel.Critical], await GetGridSeveritiesAsync(cut));

        await header.WaitForElement(".filter-popover-reset").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Null(cut.Instance.PageViewModel.SelectedLogLevel.Id);
            Assert.Empty(cut.Instance.ViewModel.Filters);
            Assert.Null(GetFiltersQueryValue(navigationManager));
        });
        Assert.Equal([LogLevel.Trace, LogLevel.Information, LogLevel.Error, LogLevel.Critical, LogLevel.None], await GetGridSeveritiesAsync(cut));

        static string? GetFiltersQueryValue(NavigationManager navigationManager) =>
            QueryHelpers.ParseQuery(new Uri(navigationManager.Uri).Query).TryGetValue("filters", out var value) ? value.ToString() : null;
    }

    [Fact]
    public async Task LogLevelHeader_EditedExclusion_ReflectedAndClearedByReset()
    {
        SetupStructureLogsServices();
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Warn);
        await AddLogAsync(repository, "api", SeverityNumber.Error);
        await AddLogAsync(repository, "api", SeverityNumber.Fatal);

        // The exclusion the header generates for Warning and Critical, after being edited to not contains in the Filters dialog.
        var editedExclusion = new FieldTelemetryFilter { Field = KnownStructuredLogFields.LevelField, Condition = FilterCondition.NotContains, Value = "Error" };
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl("api", logLevel: "warning", filters: TelemetryFilterFormatter.SerializeFiltersToString([editedExclusion])));
        var cut = Render<StructuredLogs>(p => p.Add(p => p.ResourceName, "api").Add(p => p.ViewportInformation, viewport));

        var header = cut.FindComponent<LogLevelColumnHeader>();
        Assert.Equal([LogLevel.Warning, LogLevel.Critical], header.Instance.SelectedLogLevels.Order());
        Assert.Equal([LogLevel.Warning, LogLevel.Critical], await GetGridSeveritiesAsync(cut));

        await header.Find("fluent-button").ClickAsync(new MouseEventArgs());
        await header.WaitForElement(".filter-popover-reset").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Null(cut.Instance.PageViewModel.SelectedLogLevel.Id);
            Assert.Empty(cut.Instance.ViewModel.Filters);
            Assert.Equal(StructuredLogsViewModel.SelectableLogLevels, header.Instance.SelectedLogLevels.Order());
        });
        Assert.Equal([LogLevel.Warning, LogLevel.Error, LogLevel.Critical], await GetGridSeveritiesAsync(cut));
    }

    [Fact]
    public async Task LogLevelHeader_TextPredicateAndDisabledExclusion_CountsAndSelectionStayInSync()
    {
        SetupStructureLogsServices();
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Warn, "keep");
        await AddLogAsync(repository, "api", SeverityNumber.Warn, "skip");
        await AddLogAsync(repository, "api", SeverityNumber.Error, "keep");
        await AddLogAsync(repository, "api", SeverityNumber.Fatal, "keep");

        var predicate = new FieldTelemetryFilter { Field = KnownStructuredLogFields.LevelField, Condition = FilterCondition.Contains, Value = "err" };
        var disabled = new FieldTelemetryFilter { Field = KnownStructuredLogFields.LevelField, Condition = FilterCondition.NotEqual, Value = "Critical", Enabled = false };
        var message = new FieldTelemetryFilter { Field = KnownStructuredLogFields.MessageField, Condition = FilterCondition.Equals, Value = "keep" };
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl("api", filters: TelemetryFilterFormatter.SerializeFiltersToString([predicate, disabled, message])));
        var cut = Render<StructuredLogs>(p => p.Add(p => p.ResourceName, "api").Add(p => p.ViewportInformation, viewport));

        var header = cut.FindComponent<LogLevelColumnHeader>();
        Assert.Equal([LogLevel.Error], header.Instance.SelectedLogLevels.Order());
        Assert.Equal([LogLevel.Error], await GetGridSeveritiesAsync(cut));
        Assert.Equal($"{Resources.StructuredLogs.StructuredLogsLevelColumnHeader} ({Resources.Resources.ResourcesFiltered})",
            header.Find("fluent-button").GetAttribute("aria-label"));

        await header.Find("fluent-button").ClickAsync(new MouseEventArgs());
        var warning = header.FindComponents<FluentCheckbox>()[(int)LogLevel.Warning + 1];
        var countId = warning.Find("fluent-checkbox").GetAttribute("aria-describedby");
        Assert.NotNull(countId);
        var count = header.Find($"#{countId}");
        Assert.Equal("1", count.TextContent);
        Assert.Null(count.GetAttribute("aria-hidden"));

        await cut.InvokeAsync(() => warning.Instance.ValueChanged.InvokeAsync(true));
        Assert.Equal([LogLevel.Warning, LogLevel.Error], header.Instance.SelectedLogLevels.Order());
        Assert.Equal([LogLevel.Warning, LogLevel.Error], await GetGridSeveritiesAsync(cut));
        var savedFilters = TelemetryFilterFormatter.DeserializeFiltersFromString(QueryHelpers.ParseQuery(new Uri(navigationManager.Uri).Query)["filters"].ToString());
        Assert.Collection(savedFilters,
            filter => AssertFilter(disabled, filter),
            filter => AssertFilter(message, filter),
            filter => AssertFilter(new FieldTelemetryFilter { Field = disabled.Field, Condition = disabled.Condition, Value = disabled.Value }, filter));

        await header.Find(".filter-popover-reset").ClickAsync(new MouseEventArgs());
        Assert.Collection(cut.Instance.ViewModel.Filters,
            filter => AssertFilter(disabled, filter),
            filter => AssertFilter(message, filter));
        Assert.Equal([LogLevel.Warning, LogLevel.Error, LogLevel.Critical], await GetGridSeveritiesAsync(cut));
        Assert.Equal(Resources.StructuredLogs.StructuredLogsLevelColumnHeader, header.Find("fluent-button").GetAttribute("aria-label"));

        static void AssertFilter(FieldTelemetryFilter expected, FieldTelemetryFilter actual)
        {
            Assert.True(expected.Equals(actual));
            Assert.Equal(expected.Enabled, actual.Enabled);
        }
    }

    [Fact]
    public async Task LogLevelSelect_PresetSelectedWithCustomLevels_ReplacesOnlyLevelFilters()
    {
        SetupStructureLogsServices();
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Info, "keep");
        await AddLogAsync(repository, "api", SeverityNumber.Warn, "keep");
        await AddLogAsync(repository, "api", SeverityNumber.Warn, "skip");
        await AddLogAsync(repository, "api", SeverityNumber.Error, "keep");
        await AddLogAsync(repository, "api", SeverityNumber.Fatal, "keep");

        var disabled = new FieldTelemetryFilter { Field = KnownStructuredLogFields.LevelField, Condition = FilterCondition.NotEqual, Value = "Critical", Enabled = false };
        var message = new FieldTelemetryFilter { Field = KnownStructuredLogFields.MessageField, Condition = FilterCondition.Equals, Value = "keep" };
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl("api", filters: TelemetryFilterFormatter.SerializeFiltersToString([disabled, message])));
        var cut = Render<StructuredLogs>(p => p.Add(p => p.ResourceName, "api").Add(p => p.ViewportInformation, viewport));

        string[] presets = [Resources.ControlsStrings.LabelAll, "Trace", "Debug", "Information", "Warning", "Error", "Critical"];
        var select = cut.FindComponent<LogLevelSelect>().FindComponent<FluentSelect<SelectViewModel<LogLevel?>, SelectViewModel<LogLevel?>>>();
        Assert.Equal(Resources.ControlsStrings.LabelAll, select.Instance.Value?.Name);
        Assert.Equal(presets, select.FindAll("fluent-option").Select(option => option.TextContent));

        var header = cut.FindComponent<LogLevelColumnHeader>();
        await header.Find("fluent-button").ClickAsync(new MouseEventArgs());
        foreach (var level in new[] { LogLevel.Warning, LogLevel.Error })
        {
            var checkbox = header.FindComponents<FluentCheckbox>()[(int)level + 1];
            await cut.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(false));
        }

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(Resources.ControlsStrings.LabelCustom, select.Instance.Value?.Name);
            Assert.Equal([Resources.ControlsStrings.LabelCustom, .. presets], select.FindAll("fluent-option").Select(option => option.TextContent));
        });
        Assert.Equal([LogLevel.Information, LogLevel.Critical], await GetGridSeveritiesAsync(cut));

        var warning = select.Find("fluent-option[text='Warning']");
        await select.Find("fluent-dropdown").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = warning.Id });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Warning", select.Instance.Value?.Name);
            Assert.Equal(presets, select.FindAll("fluent-option").Select(option => option.TextContent));
            Assert.Equal([LogLevel.Warning, LogLevel.Error, LogLevel.Critical], header.Instance.SelectedLogLevels.Order());

            var messageFilterText = TelemetryFilterFormatter.SerializeFiltersToString([message]);
            Assert.Equal(messageFilterText, TelemetryFilterFormatter.SerializeFiltersToString(cut.Instance.ViewModel.Filters));

            var query = QueryHelpers.ParseQuery(new Uri(navigationManager.Uri).Query);
            Assert.Equal("warning", query["logLevel"].ToString());
            Assert.Equal(messageFilterText, query["filters"].ToString());
        });
        Assert.Equal([LogLevel.Warning, LogLevel.Error, LogLevel.Critical], await GetGridSeveritiesAsync(cut));
    }

    [Fact]
    public async Task LogLevelHeader_ReopeningHidesCountsUntilFreshValuesArrive()
    {
        SetupStructureLogsServices();
        var initialCounts = new TaskCompletionSource<Dictionary<LogLevel, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshCounts = new TaskCompletionSource<Dictionary<LogLevel, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var countsTask = initialCounts.Task;
        var header = Render<LogLevelColumnHeader>(p => p
            .Add(c => c.Title, "Level")
            .Add(c => c.SelectedLogLevels, StructuredLogsViewModel.SelectableLogLevels.ToHashSet())
            .Add(c => c.HasActiveLogLevelFilters, false)
            .Add(c => c.GetCountsAsync, _ => countsTask));

        var open = header.Find("fluent-button").ClickAsync(new MouseEventArgs());
        header.WaitForAssertion(() => Assert.Single(header.FindAll("[role=status]")));
        Assert.Empty(header.FindAll(".filter-count"));
        initialCounts.SetResult(new() { [LogLevel.Trace] = 12 });
        await open;
        Assert.Equal("12", header.Find(".filter-count").TextContent);

        await header.Find(".filter-popover-done").ClickAsync(new MouseEventArgs());
        countsTask = freshCounts.Task;
        open = header.Find("fluent-button").ClickAsync(new MouseEventArgs());
        header.WaitForAssertion(() => Assert.Single(header.FindAll("[role=status]")));
        Assert.Empty(header.FindAll(".filter-count"));
        freshCounts.SetResult(new() { [LogLevel.Trace] = 5 });
        await open;
        Assert.Equal("5", header.Find(".filter-count").TextContent);
    }

    [Fact]
    public void Render_TraceIdAndSpanId_FilterAdded()
    {
        // Arrange
        SetupStructureLogsServices();

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        var uri = navigationManager.ToAbsoluteUri(DashboardUrls.StructuredLogsUrl(traceId: "123", spanId: "456"));
        navigationManager.NavigateTo(uri.OriginalString);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        // Assert
        var viewModel = cut.Instance.ViewModel;

        Assert.Collection(viewModel.Filters,
            f =>
            {
                Assert.Equal(KnownStructuredLogFields.TraceIdField, f.Field);
                Assert.Equal("123", f.Value);
            },
            f =>
            {
                Assert.Equal(KnownStructuredLogFields.SpanIdField, f.Field);
                Assert.Equal("456", f.Value);
            });
    }

    [Fact]
    public void Render_DuplicateFilters_SingleFilterAdded()
    {
        // Arrange
        SetupStructureLogsServices();

        var filter = new FieldTelemetryFilter { Field = "TestField", Condition = FilterCondition.Contains, Value = "TestValue" };
        var serializedFilter = TelemetryFilterFormatter.SerializeFiltersToString([filter, filter]);

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        var uri = navigationManager.ToAbsoluteUri(DashboardUrls.StructuredLogsUrl(filters: serializedFilter));
        navigationManager.NavigateTo(uri.OriginalString);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        // Assert
        var viewModel = cut.Instance.ViewModel;

        Assert.Collection(viewModel.Filters,
            f =>
            {
                Assert.Equal(filter.Field, f.Field);
                Assert.Equal(filter.Condition, f.Condition);
                Assert.Equal(filter.Value, f.Value);
            });
    }

    [Fact]
    public void Render_FiltersWithSpecialCharacters_SuccessfullyParsed()
    {
        // Arrange
        SetupStructureLogsServices();

        var filter1 = new FieldTelemetryFilter { Field = "Test:Field", Condition = FilterCondition.Contains, Value = "Test Value" };
        var filter2 = new FieldTelemetryFilter { Field = "Test!@#", Condition = FilterCondition.Contains, Value = "http://localhost#fragment?hi=true" };
        var filter3 = new FieldTelemetryFilter { Field = "\u2764\uFE0F", Condition = FilterCondition.Contains, Value = "\u4F60" };
        var serializedFilter = TelemetryFilterFormatter.SerializeFiltersToString([filter1, filter2, filter3]);

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        var uri = navigationManager.ToAbsoluteUri(DashboardUrls.StructuredLogsUrl(filters: serializedFilter));
        navigationManager.NavigateTo(uri.OriginalString);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        // Assert
        var viewModel = cut.Instance.ViewModel;

        Assert.Collection(viewModel.Filters,
            f =>
            {
                Assert.Equal(filter1.Field, f.Field);
                Assert.Equal(filter1.Condition, f.Condition);
                Assert.Equal(filter1.Value, f.Value);
            },
            f =>
            {
                Assert.Equal(filter2.Field, f.Field);
                Assert.Equal(filter2.Condition, f.Condition);
                Assert.Equal(filter2.Value, f.Value);
            },
            f =>
            {
                Assert.Equal(filter3.Field, f.Field);
                Assert.Equal(filter3.Condition, f.Condition);
                Assert.Equal(filter3.Value, f.Value);
            });
    }

    [Fact]
    public void Render_FocusesAccessibleScrollContainerOnInitialRender()
    {
        SetupStructureLogsServices();

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var scrollContainer = cut.Find("#structuredLogsScrollContainer");
        var scrollButton = Assert.Single(scrollContainer.QuerySelectorAll(":scope > aspire-scroll-to-bottom"));
        Assert.True(scrollButton.HasAttribute("hidden"));
        var controlsLoc = Services.GetRequiredService<IStringLocalizer<Dashboard.Resources.ControlsStrings>>();
        Assert.Equal(controlsLoc[nameof(Dashboard.Resources.ControlsStrings.ScrollToBottom)].Value, scrollButton.GetAttribute("data-scroll-to-bottom-label"));
        var grid = cut.FindComponent<AspireFluentDataGrid<LogSummary>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Dashboard.Resources.StructuredLogs>>();

        Assert.Equal("0", scrollContainer.GetAttribute("tabindex"));
        Assert.Equal("region", scrollContainer.GetAttribute("role"));
        Assert.Equal(loc[nameof(Dashboard.Resources.StructuredLogs.StructuredLogsHeader)].Value, scrollContainer.GetAttribute("aria-label"));
        Assert.Equal(VirtualizeAnchorMode.End, grid.Instance.AnchorMode);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains(JSInterop.Invocations, invocation =>
                invocation.Identifier == "focusElement" &&
                invocation.Arguments.Count == 2 &&
                string.Equals(invocation.Arguments[0]?.ToString(), "structuredLogsScrollContainer", StringComparison.Ordinal) &&
                string.Equals(invocation.Arguments[1]?.ToString(), bool.TrueString, StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task ItemsProvider_ZeroCountRefresh_ReturnsData()
    {
        SetupStructureLogsServices();

        var telemetryRepository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await telemetryRepository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords =
                        {
                            CreateLogRecord(),
                            CreateLogRecord(),
                            CreateLogRecord(),
                            CreateLogRecord(),
                            CreateLogRecord(),
                            CreateLogRecord()
                        }
                    }
                }
            }
        });
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var cut = Render<StructuredLogs>(builder => builder.Add(p => p.ViewportInformation, viewport));
        var grid = cut.FindComponent<AspireFluentDataGrid<LogSummary>>();
        await grid.InvokeAsync(() => grid.Instance.RefreshDataAsync(force: true));

        var result = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary>
        {
            StartIndex = 0,
            Count = 0
        }).AsTask());
        var refreshedResult = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary>
        {
            StartIndex = 0,
            Count = 0
        }).AsTask());

        Assert.Equal(6, result.TotalItemCount);
        Assert.Equal(6, result.Items.Count);
        var itemComparer = Assert.IsAssignableFrom<IEqualityComparer<LogSummary>>(grid.Instance.ItemComparer);
        var items = result.Items.ToArray();
        var refreshedItems = refreshedResult.Items.ToArray();
        Assert.NotSame(items[0], refreshedItems[0]);
        Assert.True(itemComparer.Equals(items[0], refreshedItems[0]));
        Assert.False(itemComparer.Equals(items[0], items[1]));
    }

    [Fact]
    public void Render_FilterDisablesBrowserAutocomplete()
    {
        SetupStructureLogsServices();

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var searches = cut.FindComponents<FluentTextInput>();
        Assert.NotEmpty(searches);
        Assert.All(searches, search => Assert.Equal("off", search.Instance.AutoComplete));
    }

    [Fact]
    public void PauseIncomingData_DisplaysPauseWarningImmediately()
    {
        SetupStructureLogsServices();

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        var cut = Render<StructuredLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();

        // The click handler flows through PauseManager and then re-renders the page, so the pause state and the
        // warning banner do not both land in the same render pass. Waiting avoids asserting on an interim render.
        cut.WaitForAssertion(() =>
        {
            Assert.True(Services.GetRequiredService<PauseManager>().AreStructuredLogsPaused(out _));
            Assert.Equal("Structured logs capture paused now", cut.Find(".pause-warning-message").TextContent.Trim());
        });
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Render_AtLogLimit_LimitMessageOnlyDisplayedForLiveRun(bool isReadOnly, int expectedMessageCount)
    {
        SetupStructureLogsServices();
        Services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(new DashboardOptions
        {
            TelemetryLimits = { MaxLogCount = 1 }
        }));
        await FluentUISetupHelpers.ConfigureTelemetryRepository(this, isReadOnly, telemetryRepository => telemetryRepository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords = { CreateLogRecord() }
                    }
                }
            }
        }));
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var cut = FluentUISetupHelpers.RenderMessageBarProviderWithPage<StructuredLogs>(this, viewport);

        var grid = cut.FindComponent<AspireFluentDataGrid<LogSummary>>();
        await grid.InvokeAsync(() => grid.Instance.RefreshDataAsync(force: true));
        cut.WaitForAssertion(() => Assert.Equal(expectedMessageCount, cut.FindComponents<DashboardMessageBar>().Count));
    }

    [Fact]
    public async Task ResourcesLayout_SelectedResourceSendsTelemetryAfterPageOpened_ShowsOnlyThatResource()
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: () => channel));
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api"));

        // The page opens before either resource has sent telemetry.
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<StructuredLogs>(0);
            builder.AddAttribute(1, nameof(StructuredLogs.ResourceName), "api");
            builder.CloseComponent();
        }));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var page = cut.FindComponent<StructuredLogs>();
        var grid = page.FindComponent<AspireFluentDataGrid<LogSummary>>();

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();

        // Another resource's error arrives before the selected resource's first telemetry.
        await AddLogAsync(repository, "worker", SeverityNumber.Error);
        await AddLogAsync(repository, "api", SeverityNumber.Info);

        // Telemetry from the selected resource scopes the page to it. The page and the layout are notified by separate
        // callbacks that can run in either order, so also wait for the layout's telemetry key that the grid queries.
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("api", page.Instance.PageViewModel.SelectedResource.Name);
            Assert.Equal(["api"], page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name) ?? []);
        });

        await AddLogAsync(repository, "worker", SeverityNumber.Error);

        var result = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary>
        {
            StartIndex = 0,
            Count = 100
        }).AsTask());

        // Another resource's logs aren't shown, and its errors aren't marked as read by viewing the selected resource.
        Assert.Equal(["api"], result.Items.Select(item => item.Resource.ResourceName));
        Assert.Equal(2, repository.GetResourceUnviewedErrorLogsCount().Single(entry => entry.Key.Name == "worker").Value);
    }

    [Fact]
    public async Task ResourcesLayout_AllResources_HiddenLogsFollowTheVisibilityToggle()
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker", hidden: true)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Info);
        await AddLogAsync(repository, "worker", SeverityNumber.Error);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<StructuredLogs>(0);
            builder.CloseComponent();
        }));
        var page = cut.FindComponent<StructuredLogs>();

        await AssertLogSourcesAsync("api");
        Assert.Equal(1, repository.GetResourceUnviewedErrorLogsCount().Single(entry => entry.Key.Name == "worker").Value);
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: true);
        await AssertLogSourcesAsync("api", "worker");
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: false);
        await AssertLogSourcesAsync("api");

        async Task AssertLogSourcesAsync(params string[] expected)
        {
            cut.WaitForAssertion(() => Assert.Equal(expected, page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name).Order()));
            var grid = page.FindComponent<AspireFluentDataGrid<LogSummary>>();
            var result = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary> { StartIndex = 0, Count = 100 }).AsTask());
            Assert.Equal(expected, result.Items.Select(item => item.Resource.ResourceName).Order());
        }
    }

    [Fact]
    public async Task ResourcesLayout_MultiSelection_OnlySelectedResourcesErrorsAreMarkedViewed()
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl() + "?resource=api&resource=worker");

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Info);
        await AddLogAsync(repository, "worker", SeverityNumber.Info);

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<StructuredLogs>(0);
            builder.AddAttribute(1, nameof(StructuredLogs.SelectedResourceNames), new[] { "api", "worker" });
            builder.CloseComponent();
        }));
        var page = cut.FindComponent<StructuredLogs>();
        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ViewModel.IsMultiSelection);
            Assert.Equal(["api", "worker"], page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name).Order().ToArray() ?? []);
        });

        await AddLogAsync(repository, "cache", SeverityNumber.Error);
        await AddLogAsync(repository, "worker", SeverityNumber.Error);

        // The page shows worker's error, so it's marked as viewed when the grid refreshes. cache isn't selected, and
        // its error stays unviewed.
        cut.WaitForAssertion(() => Assert.Equal(0, GetUnviewedErrorCount(repository, "worker")));
        Assert.Equal(1, GetUnviewedErrorCount(repository, "cache"));

        static int GetUnviewedErrorCount(SqliteTelemetryRepository repository, string name) =>
            repository.GetResourceUnviewedErrorLogsCount().Where(entry => entry.Key.Name == name).Sum(entry => entry.Value);
    }

    [Fact]
    public async Task ResourcesLayout_SelectionChangesBeforePageParameters_PreviousResourceErrorsStayUnviewed()
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl() + "?resource=api&resource=worker");

        // Of the selected resources, only worker has telemetry, so the page has a read subscription for worker.
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "worker", SeverityNumber.Info);

        // The page's parameters are fixed here. That is how the page sees a navigation until the resource list,
        // after changing its selection and raising ResourcesChanged, renders the page with the new URL's parameters.
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<StructuredLogs>(0);
            builder.AddAttribute(1, nameof(StructuredLogs.SelectedResourceNames), new[] { "api", "worker" });
            builder.CloseComponent();
        }));
        var page = cut.FindComponent<StructuredLogs>();
        cut.WaitForAssertion(() => Assert.Equal(["worker"], page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name) ?? []));

        // Select cache, which has no telemetry. The router renders the layout again on every navigation, which is
        // when the resource list updates its selection.
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl() + "?resource=cache");
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ResourceKey>>(page.Instance.ViewModel.ResourceKeys));
        });

        // worker is no longer selected, so its new error stays unviewed.
        await AddLogAsync(repository, "worker", SeverityNumber.Error);
        Assert.Equal(1, repository.GetResourceUnviewedErrorLogsCount().Where(entry => entry.Key.Name == "worker").Sum(entry => entry.Value));
    }

    [Fact]
    public async Task ResourcesLayout_TabChangesBeforePageIsReplaced_NoErrorsMarkedViewed()
    {
        SetupStructureLogsServices();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: () => channel));
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl("api"));

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync(repository, "api", SeverityNumber.Info);
        await AddLogAsync(repository, "worker", SeverityNumber.Info);

        // The body stays the structured logs page here. That is how the page sees a navigation to another tab until
        // the resource list, after changing its tab and selection and raising ResourcesChanged, replaces it.
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<StructuredLogs>(0);
            builder.AddAttribute(1, nameof(StructuredLogs.ResourceName), "api");
            builder.CloseComponent();
        }));
        var page = cut.FindComponent<StructuredLogs>();
        cut.WaitForAssertion(() => Assert.Equal(["api"], page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name) ?? []));

        // Open worker's metrics. The router renders the layout again on every navigation, which is when the resource
        // list updates its tab and selection.
        navigationManager.NavigateTo(DashboardUrls.MetricsUrl(resource: "worker"));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(ResourceTab.Metrics, cut.Instance.ViewModel.CurrentTab);
            Assert.Equal(["worker"], cut.Instance.ViewModel.SelectedResourceNames);
        });

        // The departing page shows neither resource's new errors, so both stay unviewed. It also keeps the keys it was
        // showing rather than following the destination's selection.
        await AddLogAsync(repository, "api", SeverityNumber.Error);
        await AddLogAsync(repository, "worker", SeverityNumber.Error);
        Assert.Equal(1, GetUnviewedErrorCount(repository, "api"));
        Assert.Equal(1, GetUnviewedErrorCount(repository, "worker"));
        Assert.Equal(["api"], page.Instance.ViewModel.ResourceKeys?.Select(key => key.Name) ?? []);

        static int GetUnviewedErrorCount(SqliteTelemetryRepository repository, string name) =>
            repository.GetResourceUnviewedErrorLogsCount().Where(entry => entry.Key.Name == name).Sum(entry => entry.Value);
    }

    [Theory]
    [InlineData("api")]
    [InlineData("api", "worker")]
    public async Task ResourcesLayout_OpenedWithUnviewedErrors_LogsLoadedOnce(params string[] selectedResources)
    {
        var loadCount = 0;
        var logSubscriptions = new ConcurrentBag<Subscription>();
        var loadedLogCounts = Channel.CreateUnbounded<int>();
        var firstLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueFirstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupStructureLogsServices();
        var viewport = SetupResourcesLayoutWithLogLoads(async (inner, context, cancellationToken) =>
        {
            Interlocked.Increment(ref loadCount);
            firstLoadStarted.TrySetResult();
            await continueFirstLoad.Task.WaitAsync(cancellationToken);
            var logs = await inner.GetLogSummariesAsync(context, cancellationToken);
            loadedLogCounts.Writer.TryWrite(logs.TotalItemCount);
            return logs;
        }, (subscription, _) => logSubscriptions.Add(subscription));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        foreach (var name in selectedResources)
        {
            await AddLogAsync(repository, name, SeverityNumber.Error);
        }

        RenderSelectedResources(viewport, selectedResources);
        await firstLoadStarted.Task.DefaultTimeout();

        var errorsViewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = repository.OnUnviewedErrorLogsChanged(() =>
        {
            if (repository.GetResourceUnviewedErrorLogsCount().Count == 0)
            {
                errorsViewed.TrySetResult();
            }
            return Task.CompletedTask;
        });
        continueFirstLoad.SetResult();
        await errorsViewed.Task.DefaultTimeout();
        Assert.Equal(selectedResources.Length, await loadedLogCounts.Reader.ReadAsync().AsTask().DefaultTimeout());

        // Marking the errors as viewed didn't notify the log subscriptions. Check the notifications instead of only the
        // loads because a load they cause runs in the background and could start after this check.
        Assert.NotEmpty(logSubscriptions);
        Assert.All(logSubscriptions, s => Assert.Equal(0, s.NotificationCount));
        Assert.Equal(1, Volatile.Read(ref loadCount));

        // New logs still refresh the page.
        await AddLogAsync(repository, selectedResources[0], SeverityNumber.Info);
        Assert.Equal(selectedResources.Length + 1, await loadedLogCounts.Reader.ReadAsync().AsTask().DefaultTimeout());
        Assert.Equal(2, Volatile.Read(ref loadCount));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("api", "worker")]
    public async Task ResourcesLayout_LogsAddedDuringLoad_CoalescesRefreshes(params string[] selectedResources)
    {
        var loads = 0;
        var firstRead = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRead = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSecondLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task>? notifyLogs = null;
        SetupStructureLogsServices();
        var viewport = SetupResourcesLayoutWithLogLoads(async (inner, context, cancellationToken) =>
        {
            var load = Interlocked.Increment(ref loads);
            var logs = await inner.GetLogSummariesAsync(context, cancellationToken);
            if (load == 1)
            {
                firstRead.SetResult(cancellationToken);
                await finishFirstLoad.Task.WaitAsync(cancellationToken);
            }
            else if (load == 2)
            {
                secondRead.SetResult(cancellationToken);
                await finishSecondLoad.Task.WaitAsync(cancellationToken);
            }
            return logs;
        },
        // Drive the callbacks explicitly so multiple notifications reach the page even with the subscription throttle.
        (subscription, callback) =>
        {
            subscription.Dispose();
            notifyLogs = callback;
        });
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        foreach (var name in selectedResources)
        {
            await AddLogAsync(repository, name, SeverityNumber.Info);
        }

        var cut = RenderSelectedResources(viewport, selectedResources);
        try
        {
            var firstToken = await firstRead.Task.DefaultTimeout();
            Assert.NotNull(notifyLogs);
            await AddLogAsync(repository, selectedResources[0], SeverityNumber.Info);
            var refresh = notifyLogs();
            await notifyLogs().DefaultTimeout();
            await notifyLogs().DefaultTimeout();
            Assert.False(firstToken.IsCancellationRequested);
            Assert.Equal(1, Volatile.Read(ref loads));

            finishFirstLoad.SetResult();
            var secondToken = await secondRead.Task.DefaultTimeout();
            await cut.WaitForAssertionAsync(() => Assert.Equal(selectedResources.Length + 1, GetGridRowCount()));

            await AddLogAsync(repository, selectedResources[0], SeverityNumber.Info);
            var nextRefresh = notifyLogs();
            await notifyLogs().DefaultTimeout();
            Assert.False(secondToken.IsCancellationRequested);
            Assert.Equal(2, Volatile.Read(ref loads));

            finishSecondLoad.SetResult();
            await Task.WhenAll(refresh, nextRefresh).DefaultTimeout();
            await cut.WaitForAssertionAsync(() => Assert.Equal(selectedResources.Length + 3, GetGridRowCount()));
            Assert.Equal(3, Volatile.Read(ref loads));
        }
        finally
        {
            finishFirstLoad.TrySetResult();
            finishSecondLoad.TrySetResult();
        }

        int GetGridRowCount() => int.Parse(cut.Find(".logs-grid-container [role=grid]").GetAttribute("aria-rowcount")!, System.Globalization.CultureInfo.InvariantCulture);
    }

    private ViewportInformation SetupResourcesLayoutWithLogLoads(
        Func<ITelemetryRepository, GetLogsContext, CancellationToken, Task<PagedResult<LogSummary>>> loadLogs,
        Action<Subscription, Func<Task>> onNewLogsRegistered)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<ITelemetryRepository>(provider =>
            {
                var inner = provider.GetRequiredService<SqliteTelemetryRepository>();
                return new TestTelemetryRepository(inner)
                {
                    GetLogSummariesAsyncHandler = (context, cancellationToken) => loadLogs(inner, context, cancellationToken),
                    OnNewLogsRegistered = onNewLogsRegistered
                };
            }));
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        return viewport;
    }

    private IRenderedComponent<ResourcesLayout> RenderSelectedResources(ViewportInformation viewport, string[] selectedResources)
    {
        var url = selectedResources is [var resource]
            ? DashboardUrls.StructuredLogsUrl(resource)
            : DashboardUrls.StructuredLogsUrl() + "?" + string.Join('&', selectedResources.Select(name => $"resource={name}"));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);

        return Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            // As with the router, only the route's resource is a direct parameter. The page gets several resources from the
            // query string. Passing the array here would make each layout render set the page's parameters and load logs.
            builder.OpenComponent<StructuredLogs>(0);
            if (selectedResources is [var resource])
            {
                builder.AddAttribute(1, nameof(StructuredLogs.ResourceName), resource);
            }
            builder.CloseComponent();
        }));
    }

    private static async Task<IEnumerable<LogLevel>> GetGridSeveritiesAsync(IRenderedComponent<StructuredLogs> cut)
    {
        var grid = cut.FindComponent<AspireFluentDataGrid<LogSummary>>();
        var result = await cut.InvokeAsync(() => grid.Instance.ItemsProvider!(new GridItemsProviderRequest<LogSummary>
        {
            StartIndex = 0,
            Count = 10
        }).AsTask());
        return result.Items.Select(item => item.Severity).Order();
    }

    private static Task AddLogAsync(SqliteTelemetryRepository repository, string name, SeverityNumber severity, string? message = null)
    {
        // Without an instance ID, the telemetry resource's name matches the app model resource's name.
        var resource = CreateResource(name);
        resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        return repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = resource,
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(severity: severity, message: message) } } }
            }
        });
    }

    private void SetupStructureLogsServices()
    {
        FluentUISetupHelpers.SetupFluentDivider(this);
        FluentUISetupHelpers.SetupFluentInputLabel(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentSearch(this);
        FluentUISetupHelpers.SetupFluentKeyCode(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentToolbar(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        JSInterop.SetupVoid("focusElement", _ => true).SetVoidResult();

        FluentUISetupHelpers.AddCommonDashboardServices(this);
        Services.AddSingleton<ILogger<StructuredLogs>>(NullLogger<StructuredLogs>.Instance);
        Services.AddTransient<StructuredLogsViewModel>();
    }
}
