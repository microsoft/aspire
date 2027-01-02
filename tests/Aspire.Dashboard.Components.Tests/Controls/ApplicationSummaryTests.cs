// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Web;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Time.Testing;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;
using ResourceStrings = Aspire.Dashboard.Resources.Resources;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class ApplicationSummaryTests : DashboardTestContext
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_DefaultSetting_ShowsSummaryAndOnlyAvailableLayouts(bool graphEnabled)
    {
        Services.Configure<DashboardOptions>(options => options.UI.DisableResourceGraph = !graphEnabled);
        var cut = RenderSummary();
        var outlet = Render<SectionOutlet>(builder => builder.Add(p => p.SectionName, ResourcesLayoutNames.HeaderActionsSectionName));

        cut.WaitForAssertion(() => Assert.Equal("1 of 2 resources need attention", cut.Find(".home-hero-headline").TextContent));
        Assert.Single(cut.FindAll(".home-activity"));
        Assert.Empty(cut.FindAll(".home-insights"));
        Assert.Single(cut.FindAll(".home-problems"));
        Assert.Empty(cut.FindAll(".resource-card, .home-resource-table"));
        Assert.Equal(graphEnabled ? ["Summary", "Graph"] : ["Summary"],
            outlet.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.IsType<Icons.Regular.Size20.DataUsage>(
            outlet.FindComponent<IconToggleGroup<GroupOverview>>().Instance.Options.Single(option => option.Value == GroupOverview.Summary).Icon);
    }

    [Fact]
    public async Task Render_SelectionChanges_UpdatesSummaryWithoutChangingLayout()
    {
        var cut = RenderSummary();
        cut.WaitForAssertion(() => Assert.Equal("1 of 2 resources need attention", cut.Find(".home-hero-headline").TextContent));

        await cut.InvokeAsync(() => cut.Render(builder => builder.Add(p => p.ResourceNames, ["api"])));
        cut.WaitForAssertion(() => Assert.Equal("1 resource is running", cut.Find(".home-hero-headline").TextContent));
        Assert.Single(cut.FindAll(".home-activity"));
        Assert.Empty(cut.FindAll(".home-insights"));
        Assert.Single(cut.FindAll(".home-problems"));

        await cut.InvokeAsync(() => cut.Render(builder => builder.Add(p => p.ResourceNames, ["broken"])));
        cut.WaitForAssertion(() => Assert.Equal("1 resource needs attention", cut.Find(".home-hero-headline").TextContent));
        await cut.InvokeAsync(() => cut.Render(builder => builder.Add(p => p.ResourceNames, ["api", "broken"])));
        cut.WaitForAssertion(() => Assert.Equal("1 of 2 resources need attention", cut.Find(".home-hero-headline").TextContent));
        Assert.Equal(GroupOverview.Summary, Services.GetRequiredService<DashboardViewPreferences>().GroupOverview);
    }

    [Theory]
    [InlineData(KnownResourceState.Running, 1, "1 resource is running")]
    [InlineData(KnownResourceState.Running, 2, "All 2 resources are running")]
    [InlineData(KnownResourceState.Starting, 1, "1 resource is pending")]
    [InlineData(KnownResourceState.Starting, 2, "2 of 2 resources are pending")]
    [InlineData(KnownResourceState.FailedToStart, 1, "1 resource needs attention")]
    [InlineData(KnownResourceState.FailedToStart, 2, "2 of 2 resources need attention")]
    [InlineData(KnownResourceState.ValueMissing, 1, "1 resource needs attention")]
    [InlineData(KnownResourceState.Running, 0, "No resources found")]
    public void Render_ResourceCount_UsesSingularAndPluralHeadlines(KnownResourceState state, int count, string expectedHeadline)
    {
        var resources = Enumerable.Range(0, count)
            .Select(i => ModelTestHelpers.CreateResource($"resource-{i}", state: state))
            .ToList();
        var cut = RenderSummary(resources: resources);

        cut.WaitForAssertion(() => Assert.Equal(expectedHeadline, cut.Find(".home-hero-headline").TextContent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_MissingParameters_HeadlineAndAttentionCountIncludeMissingValues(bool hasRunningResource)
    {
        // Missing values keep resources from starting, so "no resources need attention" would be wrong.
        var parameter = ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.ValueMissing);
        var cut = RenderSummary(resources: hasRunningResource
            ? [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running), parameter]
            : [parameter]);
        cut.WaitForAssertion(() => Assert.Equal("1 parameter needs a value", cut.Find(".home-hero-headline").TextContent));
        Assert.Contains("state-warning", cut.Find(".home-hero").ClassList);
        Assert.Equal("1", cut.FindAll(".home-legend-item").Single(item => item.QuerySelector(".home-legend-value + span")?.TextContent == "Need attention")
            .QuerySelector(".home-legend-value")?.TextContent);
    }

    [Fact]
    public void Render_MissingParametersAndBrokenResource_AttentionComesFirst()
    {
        var cut = RenderSummary(missingParameters: true);
        cut.WaitForAssertion(() => Assert.Equal("1 of 2 resources need attention", cut.Find(".home-hero-headline").TextContent));
        Assert.Contains("state-error", cut.Find(".home-hero").ClassList);
    }

    [Fact]
    public void Render_StoppedResources_LegendNamesFinishedNotStartedAndUnknown()
    {
        var cut = RenderSummary(resources:
        [
            ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
            ModelTestHelpers.CreateResource("job", state: KnownResourceState.Finished),
            ModelTestHelpers.CreateResource("migrator", state: KnownResourceState.Exited),
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.NotStarted),
            ModelTestHelpers.CreateResource("mystery", state: KnownResourceState.Unknown)
        ]);

        cut.WaitForAssertion(() => Assert.Equal(
            [("1", "Running"), ("2", "Finished"), ("1", "Not started"), ("1", "Unknown")],
            cut.FindAll(".home-legend-item").Select(item => (
                item.QuerySelector(".home-legend-value")!.TextContent,
                item.QuerySelector(".home-legend-value + span")!.TextContent))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Render_StatusCounts_FilterResourcePaneAndCanBeCleared(bool isDesktop)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resourceSubscriptions = new ConcurrentBag<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("build", state: KnownResourceState.Building),
                ModelTestHelpers.CreateResource("broken", state: KnownResourceState.FailedToStart, reportHealthStatus: HealthStatus.Healthy),
                ModelTestHelpers.CreateResource("logged-1", displayName: "logged", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("unhealthy", state: KnownResourceState.Running, reportHealthStatus: HealthStatus.Unhealthy),
                ModelTestHelpers.CreateResource("degraded", state: KnownResourceState.Running, reportHealthStatus: HealthStatus.Degraded),
                ModelTestHelpers.CreateResource("job", state: KnownResourceState.Finished),
                CreateWithExitCode("migrator", KnownResourceState.Exited, 0),
                CreateWithExitCode("exit-error", KnownResourceState.Exited, -1),
                CreateWithExitCode("finished-error", KnownResourceState.Finished, 1),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.NotStarted),
                ModelTestHelpers.CreateResource("mystery", state: KnownResourceState.Unknown),
                ModelTestHelpers.CreateResource("missing-parameter", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.ValueMissing),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.NotStarted)
            ],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resourceSubscriptions.Add(channel);
                return channel;
            }));
        if (isDesktop)
        {
            var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
            storage.OnGetUnprotectedAsync = key => key switch
            {
                BrowserStorageKeys.ResourcePaneGrouping => (true, "State"),
                _ => (false, null)
            };
        }

        await Services.GetRequiredService<SqliteTelemetryRepository>().AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = CreateResource("logged", "1"),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(severity: SeverityNumber.Error) } } }
            },
            new ResourceLogs
            {
                Resource = CreateResource("browser"),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord() } } }
            }
        ]);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll("button.home-legend-button").Count));

        var expected = new (string Status, string[] Rows)[]
        {
            ("Running", ["api", "degraded", "logged"]),
            ("Pending", ["build"]),
            ("Need attention", ["broken", "exit-error", "finished-error", "missing-parameter", "unhealthy"]),
            ("Finished", ["job", "migrator"]),
            ("Not started", ["worker"]),
            ("Unknown", ["mystery"])
        };
        foreach (var (index, (status, rows)) in expected.Index())
        {
            // A narrow viewport shows the filtered list in its drawer, over the overview.
            if (index > 0 && !isDesktop)
            {
                await CloseResourceDrawerAsync();
            }

            await cut.InvokeAsync(async () =>
            {
                var button = cut.FindAll("button.home-legend-button")[index];
                Assert.Equal(status, button.QuerySelector(".home-legend-value + span")!.TextContent);
                Assert.Equal(rows.Length.ToString(), button.QuerySelector(".home-legend-value")!.TextContent);
                await button.ClickAsync(new());
            });

            cut.WaitForAssertion(() =>
            {
                Assert.Equal(rows, GetPaneRowNames());
                Assert.Equal(status, cut.Find("button.home-legend-button[aria-pressed='true'] .home-legend-value + span").TextContent);
                Assert.False(cut.Find(".resource-pane").HasAttribute("hidden"));
            });
        }

        var updatedResource = ModelTestHelpers.CreateResource("mystery", state: KnownResourceState.Running);
        foreach (var subscription in resourceSubscriptions)
        {
            await subscription.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, updatedResource)]);
        }

        cut.WaitForAssertion(() => Assert.Empty(GetPaneRowNames()));
        var summary = cut.FindComponent<ApplicationSummary>();
        summary.WaitForAssertion(() =>
            Assert.Equal("0", summary.Find("button.home-legend-button[aria-pressed='true'] .home-legend-value").TextContent));

        if (!isDesktop)
        {
            await CloseResourceDrawerAsync();
        }

        await ClearOverviewPresetAsync();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api", "broken", "browser", "build", "degraded", "exit-error", "finished-error", "job", "logged", "migrator", "missing-parameter", "mystery", "parameter", "unhealthy", "worker"], GetPaneRowNames());
            Assert.Empty(cut.FindAll("button.home-legend-button[aria-pressed='true']"));
        });

        if (isDesktop)
        {
            await cut.InvokeAsync(() => cut.FindAll("button.home-legend-button")[2].ClickAsync(new()));
            await cut.InvokeAsync(() => cut.Find("#resourcePaneFilterButton").ClickAsync(new()));
            var filter = cut.FindComponent<ResourcePaneFilter>();
            var stateCheckboxes = GetStateCheckboxes();
            Assert.Equal(
                [("Building", false), ("Exited", false), ("Exited (Non-zero)", true), ("FailedToStart", true),
                    ("Finished", false), ("Finished (Non-zero)", true), ("NotStarted", false), ("Running", false),
                    ("Running (Degraded)", false), ("Running (Unhealthy)", true), ("Unknown", false), ("ValueMissing", true)],
                stateCheckboxes.Select(box => (box.Instance.Label, box.Instance.Value)));

            var unhealthy = Assert.Single(stateCheckboxes, box => box.Instance.Label == "Running (Unhealthy)");
            await unhealthy.InvokeAsync(() => unhealthy.Instance.ValueChanged.InvokeAsync(false));
            Assert.Equal(["broken", "browser", "exit-error", "finished-error", "missing-parameter"], GetPaneRowNames());
            Assert.Empty(cut.FindAll("button.home-legend-button[aria-pressed='true']"));
            Assert.False(cut.Find(".filter-popover-reset").HasAttribute("disabled"));
            await cut.InvokeAsync(() => cut.Find(".filter-popover-reset").ClickAsync(new()));
            Assert.All(stateCheckboxes, box => Assert.True(box.Instance.Value));
            Assert.Empty(cut.FindAll("button.home-legend-button[aria-pressed='true']"));

            var successfulExits = new ResourceViewModelChange[]
            {
                new(ResourceViewModelChangeType.Upsert, CreateWithExitCode("exit-error", KnownResourceState.Exited, 0)),
                new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("finished-error", state: KnownResourceState.Finished))
            };
            foreach (var subscription in resourceSubscriptions)
            {
                await subscription.Writer.WriteAsync(successfulExits);
            }
            await filter.WaitForAssertionAsync(() =>
                Assert.Equal(["Building", "Exited", "FailedToStart", "Finished", "NotStarted", "Running", "Running (Degraded)", "Running (Unhealthy)", "Unknown", "ValueMissing"],
                    GetStateCheckboxes().Select(box => box.Instance.Label)));
            await cut.InvokeAsync(() => cut.Find(".filter-popover-done").ClickAsync(new()));

            var search = cut.FindComponent<FluentTextInput>();
            await search.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("job"));
            await cut.InvokeAsync(() => cut.FindAll("button.home-legend-button")[3].ClickAsync(new()));
            Assert.Equal(["job"], GetPaneRowNames());
            await ClearOverviewPresetAsync();
            Assert.Equal(["job"], GetPaneRowNames());
            Assert.Empty(cut.FindAll("button.home-legend-button[aria-pressed='true']"));

            IEnumerable<IRenderedComponent<FluentCheckbox>> GetStateCheckboxes() =>
                filter.FindComponents<FluentCheckbox>()
                    .Where(box => box.Instance.Label is not ("(All)" or "Container" or "Parameter" or "Telemetry sources" or "Show hidden resources"));
        }

        IEnumerable<string> GetPaneRowNames() => cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name")
            .Select(name => name.TextContent.Trim()).Order(StringComparer.Ordinal);

        Task ClearOverviewPresetAsync() =>
            cut.InvokeAsync(() => cut.Find("button.home-legend-button[aria-pressed='true']").ClickAsync(new()));

        Task CloseResourceDrawerAsync() =>
            cut.InvokeAsync(() => cut.Find(".resource-pane [aria-label='Hide resource list']").ClickAsync(new()));

        static ResourceViewModel CreateWithExitCode(string name, KnownResourceState state, int exitCode) =>
            ModelTestHelpers.CreateResource(name, state, properties: new()
            {
                [KnownProperties.Resource.ExitCode] = new(KnownProperties.Resource.ExitCode, Value.ForNumber(exitCode),
                    isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false)
            });
    }

    [Fact]
    public async Task Render_HealthBarSegments_ToggleMatchingStatusButton()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("web", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("build", state: KnownResourceState.Building),
                ModelTestHelpers.CreateResource("broken", state: KnownResourceState.FailedToStart),
                ModelTestHelpers.CreateResource("job", state: KnownResourceState.Finished),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.NotStarted),
                ModelTestHelpers.CreateResource("mystery", state: KnownResourceState.Unknown)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        var expected = new (string Tooltip, string[] Rows)[]
        {
            ("2 Running", ["api", "web"]),
            ("1 Pending", ["build"]),
            ("1 Need attention", ["broken"]),
            ("1 Finished", ["job"]),
            ("1 Not started", ["worker"]),
            ("1 Unknown", ["mystery"])
        };
        cut.WaitForAssertion(() => Assert.Equal(expected.Select(e => e.Tooltip),
            cut.FindAll("button.home-health-segment").Select(segment => segment.GetAttribute("data-tooltip"))));

        foreach (var (index, (_, rows)) in expected.Index())
        {
            await ClickSegmentAsync(index);
            cut.WaitForAssertion(() =>
            {
                Assert.Equal(rows, GetPaneRowNames());
                Assert.Equal([index], GetPressedIndexes("button.home-legend-button"));
                Assert.Equal([index], GetPressedIndexes("button.home-health-segment"));
            });
        }

        await ClickSegmentAsync(expected.Length - 1);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api", "broken", "build", "job", "mystery", "web", "worker"], GetPaneRowNames());
            Assert.Empty(GetPressedIndexes("button.home-legend-button"));
            Assert.Empty(GetPressedIndexes("button.home-health-segment"));
        });

        Task ClickSegmentAsync(int index) =>
            cut.InvokeAsync(() => cut.FindAll("button.home-health-segment")[index].ClickAsync(new()));

        IEnumerable<int> GetPressedIndexes(string selector) => cut.FindAll(selector).Index()
            .Where(button => button.Item.GetAttribute("aria-pressed") == "true").Select(button => button.Index);

        IEnumerable<string> GetPaneRowNames() => cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name")
            .Select(name => name.TextContent.Trim()).Order(StringComparer.Ordinal);
    }

    [Fact]
    public void Render_HealthBarWithoutResourceList_SegmentsHaveTooltipsButNoButtons()
    {
        var cut = RenderSummary();

        cut.WaitForAssertion(() => Assert.Equal(["1 Running", "1 Need attention"],
            cut.FindAll("span.home-health-segment").Select(segment => segment.GetAttribute("data-tooltip"))));
        Assert.Empty(cut.FindAll("button.home-health-segment"));
    }

    [Theory]
    [InlineData("Failed to Provision", "error")]
    [InlineData("Unsupported: iOS requires macOS", "warning")]
    public async Task Render_CustomFailureState_NeedsAttentionUntilItRecovers(string stateText, string stateStyle)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resourceSubscriptions = new ConcurrentBag<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var failed = ModelTestHelpers.CreateResource("storage", stateText: stateText, stateStyle: stateStyle);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("web", state: KnownResourceState.Running),
                failed
            ],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resourceSubscriptions.Add(channel);
                return channel;
            }));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        AssertSummary("1 of 3 resources need attention", "state-error");
        await cut.InvokeAsync(() => cut.FindAll("button.home-legend-button")
            .Single(button => button.QuerySelector(".home-legend-value + span")!.TextContent == "Need attention").ClickAsync(new()));
        AssertPaneRows("storage");

        // The selected status is a live filter, so the resource leaves when it recovers and returns when it fails again.
        await UpdateStorageAsync(ModelTestHelpers.CreateResource("storage", stateText: "Provisioned", stateStyle: "success"));
        AssertSummary("All 3 resources are running", "state-success");
        AssertPaneRows();

        await UpdateStorageAsync(failed);
        AssertSummary("1 of 3 resources need attention", "state-error");
        AssertPaneRows("storage");

        async Task UpdateStorageAsync(ResourceViewModel resource)
        {
            foreach (var subscription in resourceSubscriptions)
            {
                await subscription.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, resource)]);
            }
        }

        void AssertSummary(string headline, string heroState) => cut.WaitForAssertion(() =>
        {
            Assert.Equal(headline, cut.Find(".home-hero-headline").TextContent);
            Assert.Contains(heroState, cut.Find(".home-hero").ClassList);
        });

        void AssertPaneRows(params string[] names) => cut.WaitForAssertion(() =>
            Assert.Equal(names, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name").Select(name => name.TextContent.Trim())));
    }

    [Fact]
    public async Task Render_StatusCounts_DistinguishCustomStatesWithTheSameLabel()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("ready", stateText: "Initializing: Azure", stateStyle: "success"),
                ModelTestHelpers.CreateResource("deploying", stateText: "Initializing: Azure", stateStyle: "info", isStateInProgress: true),
                ModelTestHelpers.CreateResource("waiting", stateText: "Initializing: Azure", stateStyle: "warning", isStateInProgress: true),
                ModelTestHelpers.CreateResource("queued", stateText: "Initializing: Azure"),
                ModelTestHelpers.CreateResource("failed", stateText: "Failed to Provision", stateStyle: "error"),
                ModelTestHelpers.CreateResource("provisioned", stateText: "Provisioned", stateStyle: "success")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        cut.WaitForAssertion(() =>
            Assert.Equal([("Running", "2"), ("Pending", "1"), ("Need attention", "2"), ("Unknown", "1")],
                cut.FindAll("button.home-legend-button").Select(button =>
                    (button.QuerySelector(".home-legend-value + span")!.TextContent, button.QuerySelector(".home-legend-value")!.TextContent))));
        Assert.Equal("2 of 6 resources need attention", cut.Find(".home-hero-headline").TextContent);

        await SelectStatusAsync("Running");
        Assert.Equal(["provisioned", "ready"], GetPaneRowNames());
        await SelectStatusAsync("Need attention");
        Assert.Equal(["failed", "waiting"], GetPaneRowNames());
        await SelectStatusAsync("Unknown");
        Assert.Equal(["queued"], GetPaneRowNames());
        await SelectStatusAsync("Pending");
        Assert.Equal(["deploying"], GetPaneRowNames());

        await cut.InvokeAsync(() => cut.Find("#resourcePaneFilterButton").ClickAsync(new()));
        var stateCheckboxes = cut.FindComponent<ResourcePaneFilter>().FindComponents<FluentCheckbox>()
            .Where(box => box.Instance.Label is not ("(All)" or "Container" or "Telemetry sources" or "Show hidden resources"))
            .ToList();
        Assert.Equal([("Failed to Provision", false), ("Initializing: Azure (Need attention)", false), ("Initializing: Azure (Unknown)", false),
                ("Initializing: Azure (Pending)", true), ("Initializing: Azure (Running)", false), ("Provisioned", false)],
            stateCheckboxes.Select(box => (box.Instance.Label, box.Instance.Value)));

        var provisioned = Assert.Single(stateCheckboxes, box => box.Instance.Label == "Provisioned");
        await provisioned.InvokeAsync(() => provisioned.Instance.ValueChanged.InvokeAsync(true));
        Assert.Empty(cut.FindAll("button.home-legend-button[aria-pressed='true']"));
        Assert.Equal(["deploying", "provisioned"], GetPaneRowNames());

        Task SelectStatusAsync(string status) => cut.InvokeAsync(() => cut.FindAll("button.home-legend-button")
            .Single(button => button.QuerySelector(".home-legend-value + span")!.TextContent == status).ClickAsync(new()));

        IEnumerable<string> GetPaneRowNames() => cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name")
            .Select(name => name.TextContent.Trim()).Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task Render_ActivityAndInsights_UseLocalizedText()
    {
        var loc = new TestStringLocalizer<ResourceStrings>();
        Services.AddSingleton<IStringLocalizer<ResourceStrings>>(loc);
        var cut = RenderSummary();

        // Parse the DOM on the renderer dispatcher so the initial telemetry render cannot
        // invalidate bUnit's node cache while the title and window assertions populate it.
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(loc[nameof(ResourceStrings.HomeLiveActivity)], cut.Find("#home-activity-title").TextContent);
            Assert.Equal(loc[nameof(ResourceStrings.HomeActivityWindow)], cut.Find(".home-activity-window").TextContent);
            Assert.Equal(loc[nameof(ResourceStrings.HomeActivityWaiting)], cut.Find(".home-chart-empty").TextContent);
        });
        Assert.Equal(
            new[] { nameof(ResourceStrings.HomeLogsLabel), nameof(ResourceStrings.HomeTracesLabel), nameof(ResourceStrings.HomeMetricsLabel) }
                .Select(key => $"0 {loc[key]}"),
            cut.FindAll(".home-activity-totals a").Select(element => element.TextContent));
        Assert.Equal(
            new[] { nameof(ResourceStrings.HomeRequestsPerMinute), nameof(ResourceStrings.HomeErrorRate), nameof(ResourceStrings.HomeP95Latency) }
                .Select(key => loc[key].Value),
            cut.FindAll(".home-stat-label").Select(element => element.TextContent));
        Assert.Equal(loc[nameof(ResourceStrings.HomeActivityChartLabel)], cut.Find(".home-chart-svg").GetAttribute("aria-label"));
        Assert.Equal(loc[nameof(ResourceStrings.HomeActivityWaiting)], cut.Find(".home-chart-empty").TextContent);
        Assert.Equal(
            new[] { nameof(ResourceStrings.HomeActivityWindowStart), nameof(ResourceStrings.HomeActivityWindowEnd) }.Select(key => loc[key].Value),
            cut.FindAll(".home-chart-axis span").Select(element => element.TextContent));
        Assert.Empty(cut.FindAll(".home-insights"));

        var now = Services.GetRequiredService<BrowserTimeProvider>().GetUtcNow().UtcDateTime.AddSeconds(-1);
        await Services.GetRequiredService<SqliteTelemetryRepository>().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource("api"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { CreateSpan("trace", "span", now, now.AddMilliseconds(10), kind: Span.Types.SpanKind.Server,
                            status: new Status { Code = Status.Types.StatusCode.Error }) }
                    }
                }
            }
        });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(loc[nameof(ResourceStrings.HomeInsightsLabel)], cut.Find(".home-insights").GetAttribute("aria-label"));
            Assert.Equal(
                new[] { nameof(ResourceStrings.HomeSlowestEndpoints), nameof(ResourceStrings.HomeBusiestResources), nameof(ResourceStrings.HomeErrorHotspots) }
                    .Select(key => loc[key].Value),
                cut.FindAll(".home-insight h2").Select(element => element.TextContent));
            Assert.Equal(
                new[] { nameof(ResourceStrings.HomeP95Label), nameof(ResourceStrings.HomeRequestsPerMinute), nameof(ResourceStrings.HomeErrorHotspotsHint) }
                    .Select(key => loc[key].Value),
                cut.FindAll(".home-insight-hint").Select(element => element.TextContent));
            var insights = cut.FindAll(".home-insight");
            Assert.Equal(loc[nameof(ResourceStrings.HomeRequestCountShort), "1"], insights[0].QuerySelector(".home-event-meta > span:last-child")!.TextContent);
            Assert.Equal(loc[nameof(ResourceStrings.HomeEndpointTooltip), "api", "Test span. Id: span", "1"],
                insights[0].QuerySelector("a")!.GetAttribute("data-tooltip"));
            Assert.Equal(
                new[] { loc[nameof(ResourceStrings.HomeRequestCount), "1"].Value, loc[nameof(ResourceStrings.HomeFailedCount), "1"].Value },
                insights[1].QuerySelectorAll(".home-event-meta > span:not([aria-hidden])").Select(element => element.TextContent));
            Assert.Equal(
                new[] { loc[nameof(ResourceStrings.HomeFailedRequestCount), "1"].Value, loc[nameof(ResourceStrings.HomeErrorLogCount), "0"].Value },
                insights[2].QuerySelectorAll(".home-event-meta > span:not([aria-hidden])").Select(element => element.TextContent));
            var bucketStart = new DateTime(now.Ticks / ApplicationSummary.s_activityBucketSize.Ticks * ApplicationSummary.s_activityBucketSize.Ticks, DateTimeKind.Utc);
            var bucketSummary = loc[nameof(ResourceStrings.HomeActivityBucketTooltip),
                FormatHelpers.FormatTimeWithOptionalDate(Services.GetRequiredService<BrowserTimeProvider>(), bucketStart), "1", "1"];
            var traceHint = loc[nameof(ResourceStrings.HomeActivityBucketErrorTraceHint)];
            var traceCaveat = loc[nameof(ResourceStrings.HomeActivityBucketTraceCaveat)];
            Assert.Equal($"{bucketSummary}\n\n{traceHint}\n{traceCaveat}",
                cut.Find(".home-chart-bar").GetAttribute("data-tooltip"));
            Assert.Equal(loc[nameof(ResourceStrings.HomeSingleRequestCount), "1"], cut.Find(".home-chart-max").TextContent);
        });
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(5, new[] { "api-TestId" })]
    [InlineData(5, new[] { "api-TestId", "broken" })]
    public async Task Render_ActivityColumns_LinkToSelectedInterval(int requestCount, string[]? resourceNames)
    {
        var bucketStart = new DateTime(2020, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var bucketEnd = bucketStart + ApplicationSummary.s_activityBucketSize;
        var times = Enumerable.Range(0, requestCount).Select(i => bucketStart.AddSeconds(i))
            .Prepend(bucketStart.AddMilliseconds(-1)).Append(bucketEnd);
        var cut = await RenderRecordingSummaryAsync(writer => writer.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource("api"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            times.Select((time, i) => CreateSpan($"trace-{i}", $"span-{i}", time, time.AddMilliseconds(5),
                                kind: Span.Types.SpanKind.Server,
                                status: new Status { Code = i == 1 || time == bucketEnd ? Status.Types.StatusCode.Error : Status.Types.StatusCode.Ok }))
                        }
                    }
                }
            }
        }));
        var repository = Services.GetRequiredService<DashboardDataSource>().TelemetryRepository;
        var resourceKeys = resourceNames is null ? null : repository.GetResources().Select(resource => resource.ResourceKey).ToList();
        await cut.InvokeAsync(() => cut.Render(builder => builder
            .Add(p => p.ResourceNames, resourceNames)
            .Add(p => p.TelemetryResourceKeys, resourceKeys)));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(requestCount == 1 ? "1 request" : "5 requests", cut.Find(".home-chart-max").TextContent);
            Assert.Equal(3, cut.FindAll(".home-chart-svg > g").Count);
        });
        var column = cut.FindAll(".home-chart-svg > g")[1];
        var links = column.QuerySelectorAll("a");
        string[] expectedSegments = requestCount == 1 ? ["error"] : ["ok", "error"];
        Assert.Equal(expectedSegments, links.Select(link => Assert.Single(link.Children).ClassName));
        Assert.Equal("group", cut.Find(".home-chart-svg").GetAttribute("role"));

        foreach (var link in links)
        {
            var failed = link.QuerySelector("rect.error") is not null;
            Assert.Equal(link.GetAttribute("data-tooltip"), link.GetAttribute("aria-label"));
            var uri = new Uri(new Uri("http://localhost"), link.GetAttribute("href"));
            Assert.Equal("/traces", uri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal(resourceNames, query.GetValues(DashboardUrls.ResourceSelectionQueryName));
            var filters = TelemetryFilterFormatter.DeserializeFiltersFromString(query["filters"]!);
            List<(string Field, FilterCondition Condition, string Value)> expectedFilters =
            [
                (KnownTraceFields.TimestampField, FilterCondition.GreaterThanOrEqual, "2020-01-15T12:00:00Z"),
                (KnownTraceFields.TimestampField, FilterCondition.LessThan, "2020-01-15T12:00:30Z")
            ];
            if (failed)
            {
                expectedFilters.Add((KnownTraceFields.StatusField, FilterCondition.Equals, nameof(OtlpSpanStatusCode.Error)));
            }
            Assert.Equal(expectedFilters, filters.Select(filter => (filter.Field, filter.Condition, filter.Value)));

            var result = await repository.GetTraceSummariesAsync(new GetTracesRequest
            {
                ResourceKeys = resourceKeys ?? [],
                StartIndex = 0,
                Count = 100,
                Filters = [.. filters]
            }, CancellationToken.None);
            Assert.Equal(failed ? 1 : requestCount, result.PagedResult.TotalItemCount);
        }
    }

    [Fact]
    public async Task Render_ActivityLinks_PreserveSingleQueryStringSelection()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api-1", displayName: "api", state: KnownResourceState.Finished, resourceType: "Project"),
                ModelTestHelpers.CreateResource("worker-1", displayName: "worker", state: KnownResourceState.Finished, resourceType: "Project")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            isReadOnly: true),
            configureServices: services => FluentUISetupHelpers.AddTelemetryRepositoryConfiguration(services, readOnly: true));

        var apiTime = new DateTime(2020, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        await FluentUISetupHelpers.SeedTelemetryRepositoryAsync(this, writer => writer.AddTracesAsync(new AddContext(),
            [CreateServerRequest("api", apiTime), CreateServerRequest("worker", apiTime + ApplicationSummary.s_activityBucketSize)]));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources?resource=api");

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        var summary = cut.WaitForComponent<ApplicationSummary>();
        summary.WaitForAssertion(() =>
        {
            var link = Assert.Single(summary.FindAll(".home-chart-bar"));
            var uri = new Uri(new Uri("http://localhost"), link.GetAttribute("href"));
            Assert.Equal("/traces", uri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("2020-01-15T12:00:00Z", TelemetryFilterFormatter.DeserializeFiltersFromString(query["filters"]!)[0].Value);
            Assert.Equal("api", query[DashboardUrls.ResourceSelectionQueryName]);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Render_ActivityLinks_FollowTelemetrySourcesFilter(bool appHasRequests)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api-1", displayName: "api", state: KnownResourceState.Finished, resourceType: "Project")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            isReadOnly: true),
            configureServices: services => FluentUISetupHelpers.AddTelemetryRepositoryConfiguration(services, readOnly: true));

        var apiTime = new DateTime(2020, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var browserTime = apiTime + ApplicationSummary.s_activityBucketSize;
        await FluentUISetupHelpers.SeedTelemetryRepositoryAsync(this, writer => writer.AddTracesAsync(new AddContext(),
            appHasRequests ? [CreateServerRequest("api", apiTime), CreateServerRequest("browser", browserTime)] : [CreateServerRequest("browser", browserTime)]));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneKinds ? (true, string.Empty) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));

        var summary = cut.WaitForComponent<ApplicationSummary>();
        summary.WaitForAssertion(AssertAppScope);
        await cut.Find("#resourcePaneFilterButton").ClickAsync(new());
        var showGroup = cut.Find(".resource-filter-group-header");
        if (showGroup.GetAttribute("aria-expanded") == "false")
        {
            await showGroup.ClickAsync(new());
        }

        await SetShowTelemetrySourcesAsync(true);
        summary.WaitForAssertion(() =>
        {
            var links = summary.FindAll(".home-chart-bar");
            Assert.Equal(appHasRequests ? 2 : 1, links.Count);
            Assert.Equal("2020-01-15T12:00:30Z", GetBucketStart(links[^1].GetAttribute("href")!));
        });

        await SetShowTelemetrySourcesAsync(false);
        summary.WaitForAssertion(AssertAppScope);

        void AssertAppScope()
        {
            if (appHasRequests)
            {
                var link = Assert.Single(summary.FindAll(".home-chart-bar"));
                Assert.Equal("2020-01-15T12:00:00Z", GetBucketStart(link.GetAttribute("href")!));
            }
            else
            {
                Assert.Equal("No requests were recorded in this run.", summary.Find(".home-chart-empty").TextContent);
                Assert.Empty(summary.FindAll(".home-chart-bar"));
            }
        }

        Task SetShowTelemetrySourcesAsync(bool shown) => cut.InvokeAsync(() => cut.FindComponents<FluentCheckbox>()
            .Single(checkbox => checkbox.Instance.Label == "Telemetry sources").Instance.ValueChanged.InvokeAsync(shown));

        static string GetBucketStart(string href)
        {
            var query = HttpUtility.ParseQueryString(new Uri(new Uri("http://localhost"), href).Query);
            return TelemetryFilterFormatter.DeserializeFiltersFromString(query["filters"]!)[0].Value;
        }
    }

    private static ResourceSpans CreateServerRequest(string resource, DateTime time) => new()
    {
        Resource = CreateResource(resource, "1"),
        ScopeSpans =
        {
            new ScopeSpans
            {
                Scope = CreateScope(),
                Spans = { CreateSpan($"trace-{resource}", $"span-{resource}", time, time.AddMilliseconds(5), kind: Span.Types.SpanKind.Server) }
            }
        }
    };

    [Fact]
    public async Task Render_GraphSetting_ShowsTheResourceGraph()
    {
        var module = JSInterop.SetupModule("/js/app-resourcegraph.js");
        module.Mode = JSRuntimeMode.Loose;
        var cut = RenderSummary(resources:
        [
            ModelTestHelpers.CreateResource("worker", resourceType: KnownResourceTypes.Project, state: KnownResourceState.FailedToStart),
            ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project, state: KnownResourceState.Running),
            ModelTestHelpers.CreateResource("z-cache", resourceType: KnownResourceTypes.Container, state: KnownResourceState.Running)
        ]);

        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetGroupOverviewAsync(GroupOverview.Graph));

        cut.WaitForAssertion(() => Assert.False(cut.Find(".home-resource-graph-layout").HasAttribute("hidden")));
        Assert.Empty(cut.FindAll(".home-hero"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "initializeResourcesGraph");
        cut.WaitForAssertion(() =>
        {
            var update = module.Invocations.Last(invocation => invocation.Identifier == "updateResourcesGraph");
            var resources = Assert.IsType<List<ResourceDto>>(update.Arguments[0]);
            Assert.Equal(["z-cache", "api", "worker"], resources.Select(resource => resource.Name));
        });
    }

    [Fact]
    public async Task Render_GraphVisibilityChanges_UpdateHiddenNodesAndEdges()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", relationships: [new("worker", "Reference")]),
                ModelTestHelpers.CreateResource("worker", hidden: true)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var module = JSInterop.SetupModule("/js/app-resourcegraph.js");
        module.Mode = JSRuntimeMode.Loose;
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetGroupOverviewAsync(GroupOverview.Graph));

        cut.WaitForAssertion(() => AssertGraph(showHidden: false));
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: true);
        cut.WaitForAssertion(() => AssertGraph(showHidden: true));
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: false);
        cut.WaitForAssertion(() => AssertGraph(showHidden: false));

        void AssertGraph(bool showHidden)
        {
            var update = module.Invocations.Last(invocation => invocation.Identifier == "updateResourcesGraph");
            var nodes = Assert.IsType<List<ResourceDto>>(update.Arguments[0]);
            Assert.Equal(showHidden ? ["api", "worker"] : ["api"], nodes.Select(node => node.Name));
            Assert.Equal(showHidden ? ["worker"] : [], nodes[0].ReferencedNames);
            if (showHidden)
            {
                Assert.True(nodes[1].IsHidden);
            }
        }
    }

    [Fact]
    public async Task Render_GraphSelectionChanges_UpdateResourcesImmediately()
    {
        var module = JSInterop.SetupModule("/js/app-resourcegraph.js");
        module.Mode = JSRuntimeMode.Loose;
        var cut = RenderSummary();
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetGroupOverviewAsync(GroupOverview.Graph));
        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraph"));

        List<ResourceDto> GetGraphResources() =>
            Assert.IsType<List<ResourceDto>>(module.Invocations.Last(invocation => invocation.Identifier == "updateResourcesGraph").Arguments[0]);

        await cut.InvokeAsync(() => cut.Render(builder => builder.Add(p => p.ResourceNames, ["api"])));
        cut.WaitForAssertion(() => Assert.Equal(["api"], GetGraphResources().Select(resource => resource.Name)));

        await cut.InvokeAsync(() => cut.Render(builder => builder.Add(p => p.ResourceNames, null)));
        cut.WaitForAssertion(() => Assert.Equal(["api", "broken"], GetGraphResources().Select(resource => resource.Name).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("api", false, false)]
    [InlineData("no-matches", false, false)]
    [InlineData("api", true, false)]
    [InlineData("no-matches", true, false)]
    [InlineData("api", true, true)]
    public async Task GraphTagSelection_UsesGraphScopeInsteadOfSidebarSearch(string search, bool scoped, bool ctrlKey)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api-1", displayName: "api"),
                ModelTestHelpers.CreateResource("api-2", displayName: "api"),
                ModelTestHelpers.CreateResource("api-hidden", displayName: "api", hidden: true),
                ModelTestHelpers.CreateResource("cache"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("other"),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter),
                ModelTestHelpers.CreateResource("hidden-parameter", resourceType: KnownResourceTypes.Parameter, hidden: true)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        foreach (var name in new[] { "api", "worker", "other", "parameter", "hidden-parameter" })
        {
            await tags.AddTagAsync(name, "Backend");
        }

        var module = JSInterop.SetupModule("/js/app-resourcegraph.js");
        module.Mode = JSRuntimeMode.Loose;
        Services.GetRequiredService<NavigationManager>().NavigateTo(scoped
            ? "/resources?resource=api-1&resource=cache&resource=worker"
            : DashboardUrls.ResourceListUrl());
        var layout = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Overview>(0);
            body.CloseComponent();
        }));
        layout.WaitForAssertion(() => Assert.True(layout.Instance.ViewModel.IsLoaded));
        var sidebarSearch = layout.FindComponent<FluentTextInput>();
        await sidebarSearch.InvokeAsync(() => sidebarSearch.Instance.ValueChanged.InvokeAsync(search));
        Assert.Equal(search == "api" ? ["api-1", "api-2"] : [],
            layout.FindAll(".resource-tag-group .resource-row-name").Select(row => row.TextContent.Trim()));

        await layout.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetGroupOverviewAsync(GroupOverview.Graph));
        layout.WaitForAssertion(() =>
        {
            var update = module.Invocations.Last(invocation => invocation.Identifier == "updateResourcesGraph");
            var nodes = Assert.IsType<List<ResourceDto>>(update.Arguments[0]);
            Assert.Equal(scoped ? ["api-1", "cache", "worker"] : ["api-1", "api-2", "cache", "other", "worker"],
                nodes.Select(resource => resource.Name));
            Assert.Equal(scoped ? ["api-1", "worker"] : ["api-1", "api-2", "other", "worker"],
                nodes.Where(resource => resource.Tags.Any(tag => tag.Name == "Backend")).Select(resource => resource.Name));
        });

        var initialize = Assert.Single(module.Invocations, invocation => invocation.Identifier == "initializeResourcesGraph");
        var interop = Assert.IsType<DotNetObjectReference<ApplicationSummary.ApplicationSummaryInterop>>(initialize.Arguments[0]).Value;
        await layout.InvokeAsync(() => interop.SelectTagGroup("bAcKeNd", new MouseEventArgs { CtrlKey = ctrlKey }));
        layout.Render();

        // Ctrl+click adds the group to the selection, so the untagged cache resource stays selected.
        string[] expected = (scoped, ctrlKey) switch
        {
            (true, true) => ["api-1", "api-2", "cache", "parameter", "worker"],
            (true, false) => ["api-1", "api-2", "parameter", "worker"],
            _ => ["api-1", "api-2", "other", "parameter", "worker"]
        };
        layout.WaitForAssertion(() => Assert.Equal(expected, layout.Instance.ViewModel.SelectedResourceNames.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task Render_GraphSettingWhenGraphDisabled_ShowsSummary()
    {
        Services.Configure<DashboardOptions>(options => options.UI.DisableResourceGraph = true);
        var cut = RenderSummary();
        var outlet = Render<SectionOutlet>(builder => builder.Add(p => p.SectionName, ResourcesLayoutNames.HeaderActionsSectionName));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await cut.InvokeAsync(() => preferences.SetGroupOverviewAsync(GroupOverview.Graph));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".home-hero")));
        Assert.Equal(GroupOverview.Summary, preferences.GroupOverview);
        Assert.True(cut.Find(".home-resource-graph-layout").HasAttribute("hidden"));
        Assert.Equal(["Summary"], outlet.FindAll(".icon-toggle").Select(button => button.GetAttribute("aria-label")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Render_LayoutToggleChangesViewsWithMissingParameters(bool isDesktop, bool missingParameters)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: !isDesktop);
        JSInterop.SetupModule("/js/app-resourcegraph.js").Mode = JSRuntimeMode.Loose;
        var cut = RenderSummary(viewport, missingParameters);
        var outlet = Render<SectionOutlet>(builder => builder.Add(p => p.SectionName, ResourcesLayoutNames.HeaderActionsSectionName));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        // Keep header DOM reads on the dispatcher so a telemetry rerender cannot
        // leave bUnit's node cache holding a replaced click handler.
        await outlet.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Layout", outlet.Find(".icon-toggle-group").GetAttribute("aria-label"));
            Assert.Equal(["Summary", "Graph"], outlet.FindAll(".icon-toggle").Select(button => button.GetAttribute("aria-label")));
            Assert.Equal(missingParameters ? 1 : 0, outlet.FindAll(".missing-parameters-link").Count);
            Assert.Equal("true", outlet.Find("[aria-label='Summary']").GetAttribute("aria-pressed"));
            if (missingParameters)
            {
                Assert.Contains("parameter", outlet.Find(".missing-parameters-link").GetAttribute("href"));
            }
        });

        await outlet.InvokeAsync(() => outlet.Find("[aria-label='Graph']").ClickAsync());
        cut.WaitForAssertion(() => Assert.False(cut.Find(".home-resource-graph-layout").HasAttribute("hidden")));
        Assert.Equal(GroupOverview.Graph, preferences.GroupOverview);
        await outlet.InvokeAsync(() => Assert.Equal("true", outlet.Find("[aria-label='Graph']").GetAttribute("aria-pressed")));

        await outlet.InvokeAsync(() => outlet.Find("[aria-label='Summary']").ClickAsync());
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".home-hero")));
        Assert.Equal(GroupOverview.Summary, preferences.GroupOverview);
        await outlet.InvokeAsync(() => Assert.Equal("true", outlet.Find("[aria-label='Summary']").GetAttribute("aria-pressed")));
    }

    [Fact]
    public async Task Recording_ActivityWindowEndsAtLastRequest()
    {
        // Much older than the activity window, which would be empty if it ended at the current time.
        var requestTime = new DateTime(2020, 1, 15, 12, 0, 10, DateTimeKind.Utc);
        var cut = await RenderRecordingSummaryAsync(writer => writer.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = TelemetryTestHelpers.CreateResource(),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = TelemetryTestHelpers.CreateScope(),
                        Spans =
                        {
                            TelemetryTestHelpers.CreateSpan(traceId: "1", spanId: "1", startTime: requestTime, endTime: requestTime.AddSeconds(1), kind: Span.Types.SpanKind.Server)
                        }
                    }
                }
            }
        }));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Activity", cut.Find("#home-activity-title").TextContent);
            Assert.Empty(cut.FindAll(".home-live-dot"));
            Assert.Single(cut.FindAll(".home-chart-bar"));
            Assert.Equal(2, cut.FindAll(".home-chart-axis span").Count);
        });
    }

    [Fact]
    public async Task Recording_ManyErrorLogsAfterWindow_DoesNotHideErrorsInWindow()
    {
        var requestTime = new DateTime(2020, 1, 15, 12, 0, 10, DateTimeKind.Utc);
        var cut = await RenderRecordingSummaryAsync(async writer =>
        {
            await writer.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans
                {
                    Resource = TelemetryTestHelpers.CreateResource(),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = TelemetryTestHelpers.CreateScope(),
                            Spans =
                            {
                                TelemetryTestHelpers.CreateSpan(traceId: "1", spanId: "1", startTime: requestTime, endTime: requestTime.AddSeconds(1), kind: Span.Types.SpanKind.Server)
                            }
                        }
                    }
                }
            });

            // More logs after the window than the activity summary reads, and one in the window.
            var logTimes = Enumerable.Range(1, 501).Select(i => requestTime.AddHours(1).AddSeconds(i)).Prepend(requestTime);
            await writer.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = TelemetryTestHelpers.CreateResource(),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = TelemetryTestHelpers.CreateScope(),
                            LogRecords =
                            {
                                logTimes.Select(time => TelemetryTestHelpers.CreateLogRecord(time: time, observedTime: time, severity: SeverityNumber.Error)),
                                TelemetryTestHelpers.CreateLogRecord(time: requestTime, severity: SeverityNumber.Unspecified)
                            }
                        }
                    }
                }
            });
        });

        cut.WaitForAssertion(() =>
        {
            var hotspot = cut.FindAll(".home-event-meta span").Select(span => span.TextContent);
            Assert.Contains("1 error logs", hotspot);
        }, DefaultWaitTimeout);
    }

    [Fact]
    public async Task Recording_WithoutRequests_HidesActivityAxis()
    {
        var cut = await RenderRecordingSummaryAsync(_ => Task.CompletedTask);

        cut.WaitForAssertion(() => Assert.Equal("No requests were recorded in this run.", cut.Find(".home-chart-empty").TextContent));
        Assert.Empty(cut.FindAll(".home-chart-axis"));
    }

    [Fact]
    public async Task Live_InitialScopeAndSelectionChangeLoadWithoutWaitingForLiveRefresh()
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ComponentFactories.Add(() =>
        {
            var summary = Activator.CreateInstance<ApplicationSummary>();
            summary.TelemetryRefreshDelayAsync = (_, cancellationToken) =>
            {
                holding.TrySetResult();
                return held.Task.WaitAsync(cancellationToken);
            };
            return summary;
        });

        // A scoped initial render must not show the request belonging to the unselected resource.
        var context = await RenderLiveSummaryAsync(GroupOverview.Summary, resourceNames: ["missing"], resourceKeys: []);
        var cut = context.Summary;
        cut.WaitForAssertion(() => Assert.Equal("0", cut.Find(".home-activity-totals a:nth-child(2) strong").TextContent));

        context.Timers.Advance(ApplicationSummary.s_activityBucketSize);
        await holding.Task.WaitAsync(DefaultWaitTimeout);

        await cut.InvokeAsync(() => cut.Render(builder => builder
            .Add(p => p.ResourceNames, ["TestService-TestId"])
            .Add(p => p.TelemetryResourceKeys, [new("TestService", "TestId")])));
        cut.WaitForAssertion(() => Assert.Equal("1", cut.Find(".home-activity-totals a:nth-child(2) strong").TextContent));
    }

    [Fact]
    public async Task Live_RequestsAgeOutOfActivityWindowWithoutNewTelemetry()
    {
        var context = await RenderLiveSummaryAsync(GroupOverview.Summary);
        var cut = context.Summary;
        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".home-chart-bar"));
            Assert.Collection(cut.FindAll(".home-stat-value").Skip(1),
                stat => Assert.NotEmpty(stat.TextContent),
                stat => Assert.NotEmpty(stat.TextContent));
        }, DefaultWaitTimeout);
        var requestRate = cut.Find(".home-stat-value").TextContent;

        context.Clock.UtcNow += TimeSpan.FromMinutes(16);
        context.Timers.Advance(TimeSpan.FromSeconds(30));

        // The request rate, error rate and latency expire with the request, not only the chart.
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".home-chart-bar"));
            Assert.Collection(cut.FindAll(".home-stat-value").Skip(1),
                stat => Assert.Contains("empty-data", stat.ClassList),
                stat => Assert.Contains("empty-data", stat.ClassList));
            Assert.NotEqual(requestRate, cut.Find(".home-stat-value").TextContent);
        }, DefaultWaitTimeout);
    }

    [Fact]
    public async Task Live_GraphSkipsActivityAndSummaryLoadsImmediately()
    {
        JSInterop.SetupModule("/js/app-resourcegraph.js").Mode = JSRuntimeMode.Loose;
        ComponentFactories.Add(() =>
        {
            var summary = Activator.CreateInstance<ApplicationSummary>();
            summary.TelemetryRefreshDelayAsync = (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token);
            return summary;
        });
        var context = await RenderLiveSummaryAsync(GroupOverview.Graph);
        context.Timers.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, Volatile.Read(ref context.RequestQueries.Count));

        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await context.Summary.InvokeAsync(() => preferences.SetGroupOverviewAsync(GroupOverview.Summary));
        await context.Summary.WaitForAssertionAsync(() => Assert.Single(context.Summary.FindAll(".home-chart-bar")));
        Assert.Equal(1, Volatile.Read(ref context.RequestQueries.Count));
    }

    [Fact]
    public async Task Live_DisposalStopsPeriodicRefresh()
    {
        var context = await RenderLiveSummaryAsync(GroupOverview.Summary);
        context.Summary.WaitForAssertion(() => Assert.Single(context.Summary.FindAll(".home-chart-bar")), DefaultWaitTimeout);

        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);
        var queries = Volatile.Read(ref context.RequestQueries.Count);
        context.Timers.Advance(TimeSpan.FromSeconds(30));

        // Longer than the delay before a queued refresh runs.
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(queries, Volatile.Read(ref context.RequestQueries.Count));
    }

    private async Task<LiveSummaryContext> RenderLiveSummaryAsync(GroupOverview overview, IReadOnlyList<string>? resourceNames = null, IReadOnlyList<ResourceKey>? resourceKeys = null)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var timers = new FakeTimeProvider();
        var clock = new TestTimeProvider { Timers = timers };
        var requestQueries = new QueryCounter();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("TestService-TestId", state: KnownResourceState.Running, resourceType: "Project")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services =>
            {
                services.AddSingleton<BrowserTimeProvider>(clock);
                services.AddSingleton<ITelemetryRepository>(provider =>
                {
                    var inner = provider.GetRequiredService<SqliteTelemetryRepository>();
                    return new TestTelemetryRepository(inner)
                    {
                        GetRequestSpansAsyncHandler = (request, token) =>
                        {
                            Interlocked.Increment(ref requestQueries.Count);
                            return inner.GetRequestSpansAsync(request, token);
                        }
                    };
                });
            });

        var requestTime = clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
        await Services.GetRequiredService<SqliteTelemetryRepository>().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = TelemetryTestHelpers.CreateResource(),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = TelemetryTestHelpers.CreateScope(),
                        Spans =
                        {
                            TelemetryTestHelpers.CreateSpan(traceId: "1", spanId: "1", startTime: requestTime, endTime: requestTime.AddMilliseconds(5), kind: Span.Types.SpanKind.Server)
                        }
                    }
                }
            }
        });

        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await preferences.EnsureLoadedAsync();
        await preferences.SetGroupOverviewAsync(overview);
        var cut = Render<ApplicationSummary>(builder => builder
            .AddCascadingValue(viewport)
            .Add(p => p.ResourceNames, resourceNames)
            .Add(p => p.TelemetryResourceKeys, resourceKeys));
        return new LiveSummaryContext(cut, clock, timers, requestQueries);
    }

    private async Task<IRenderedComponent<ApplicationSummary>> RenderRecordingSummaryAsync(Func<ITelemetryRepositoryWriter, Task> seed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Finished, resourceType: "Project")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            isReadOnly: true),
            configureServices: services => FluentUISetupHelpers.AddTelemetryRepositoryConfiguration(services, readOnly: true));
        await FluentUISetupHelpers.SeedTelemetryRepositoryAsync(this, seed);

        var cut = Render<ApplicationSummary>(builder => builder.AddCascadingValue(viewport));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetGroupOverviewAsync(GroupOverview.Summary));
        return cut;
    }

    private IRenderedComponent<ApplicationSummary> RenderSummary(ViewportInformation? viewport = null, bool missingParameters = false,
        IList<ResourceViewModel>? resources = null)
    {
        viewport ??= new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: resources ??
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("broken", state: KnownResourceState.FailedToStart, resourceType: "Container"),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter,
                    state: missingParameters ? KnownResourceState.ValueMissing : KnownResourceState.Running)
            ],
            resourceChannelProvider: () => channel));

        return Render<ApplicationSummary>(builder => builder.AddCascadingValue(viewport));
    }

    private sealed class QueryCounter
    {
        public int Count;
    }

    private sealed record LiveSummaryContext(IRenderedComponent<ApplicationSummary> Summary, TestTimeProvider Clock, FakeTimeProvider Timers, QueryCounter RequestQueries);
}
