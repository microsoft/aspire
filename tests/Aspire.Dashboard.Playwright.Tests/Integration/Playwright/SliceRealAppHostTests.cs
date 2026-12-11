// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOTNETPROJECT001 // Tests the experimental file-based .NET project support.
#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Aspire.TestUtilities;
using Aspire.Templates.Tests;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class SliceRealAppHostTests(PlaywrightFixture playwrightFixture, ITestOutputHelper testOutputHelper)
    : IClassFixture<PlaywrightFixture>
{
    private const string FrontendGroup = "frontend";
    private const string BackendGroup = "backend";
    private const string ReplicaResourceName = "frontend-replica";
    private const string ChildResourceName = "frontend-child";
    private const string ReferencedResourceName = "referenced-only";
    private const string BackendResourceName = "backend-service";
    private const string DeferredResourceName = "deferred-project";
    private const string CallbackResourceName = "callback-resource";
    private const string BlockedResourceName = "orderprocessor";
    private const string BlockerResourceName = "messaging";

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task SliceFilterUsesEffectiveMembershipWithoutStartingResources()
    {
        using (var workspace = TemporaryWorkspace.Create(testOutputHelper))
        {
            CopyFixtureToWorkspace(workspace.Path);
            var workspacePath = workspace.Path;
            var replicaSourcePath = Path.Combine(workspacePath, "ReplicaResource.cs");
            var deferredProjectPath = Path.Combine(workspacePath, "DeferredProject", "DeferredProject.csproj");
            var buildMarkerPath = Path.Combine(workspacePath, "DeferredProject", "build.marker");
            var argumentCallbackCount = 0;
            var environmentCallbackCount = 0;

            await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.SliceAppHost>(
                new DistributedApplicationTestingBuilderOptions { EnableDashboard = true },
                []);
            builder.Configuration["Aspire:Slice"] = FrontendGroup;
            var frontendSlice = builder.AddSlice(FrontendGroup);
            var backendSlice = builder.AddSlice(BackendGroup);

            var replica = builder.AddDotnetProject(
                    ReplicaResourceName,
                    replicaSourcePath,
                    options => options.ExcludeLaunchProfile = true)
                .WithSlices(frontendSlice)
                .WithReplicas(2);

            var blocker = builder.AddDotnetProject(
                    BlockerResourceName,
                    replicaSourcePath,
                    options => options.ExcludeLaunchProfile = true)
                .WithExplicitStart();

            builder.AddDotnetProject(
                    BlockedResourceName,
                    replicaSourcePath,
                    options => options.ExcludeLaunchProfile = true)
                .WithSlices(frontendSlice)
                .WithExplicitStart()
                .WaitFor(blocker);

            builder.AddResource(new ChildExecutableResource(ChildResourceName, replica.Resource, workspacePath))
                .WithExplicitStart()
                .WithArgs("--info");

            builder.AddExecutable(ReferencedResourceName, "dotnet", workspacePath, "--info")
                .WithExplicitStart()
                .WithReferenceRelationship(replica);

            builder.AddExecutable(BackendResourceName, "dotnet", workspacePath, "--info")
                .WithSlices(backendSlice);

            builder.AddDotnetProject(
                    DeferredResourceName,
                    deferredProjectPath,
                    options => options.ExcludeLaunchProfile = true)
                .WithExplicitStart();

            builder.AddExecutable(CallbackResourceName, "dotnet", workspacePath)
                .WithExplicitStart()
                .WithArgs(_ => Interlocked.Increment(ref argumentCallbackCount))
                .WithEnvironment(_ => Interlocked.Increment(ref environmentCallbackCount));

            await using var app = await builder.BuildAsync();
            await app.StartAsync().WaitAsync(TestConstants.LongTimeoutTimeSpan);

            Assert.False(File.Exists(buildMarkerPath), "The deferred project was built while the AppHost started.");
            Assert.Equal(0, Volatile.Read(ref argumentCallbackCount));
            Assert.Equal(0, Volatile.Read(ref environmentCallbackCount));

            using var cancellationTokenSource = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
            var dashboardUri = await app.GetDashboardUrlAsync(cancellationTokenSource.Token);
            await using var context = await playwrightFixture.CreateContextAsync(new BrowserNewContextOptions
            {
                BaseURL = dashboardUri.GetLeftPart(UriPartial.Authority),
                Locale = CultureInfo.CurrentUICulture.Name
            });
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(1440, 900);
            await page.GotoAsync(dashboardUri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded });

            var replicaRows = GetRowsByDisplayName(page, ReplicaResourceName);
            await Assertions.Expect(replicaRows).ToHaveCountAsync(2, new() { Timeout = TestConstants.LongTimeoutDuration });
            foreach (var row in await replicaRows.AllAsync())
            {
                await Assertions.Expect(DashboardResourceAssertions.RowState(row, "Running")).ToBeVisibleAsync();
            }

            string[] visibleNotStartedResources =
            [
                ChildResourceName,
                BlockedResourceName
            ];
            string[] excludedResources =
            [
                ReferencedResourceName,
                BackendResourceName,
                DeferredResourceName,
                CallbackResourceName,
                BlockerResourceName
            ];
            foreach (var resourceName in visibleNotStartedResources)
            {
                var row = GetRowsByDisplayName(page, resourceName);
                await Assertions.Expect(row).ToHaveCountAsync(1);
                await Assertions.Expect(DashboardResourceAssertions.RowState(row, "Not started")).ToBeVisibleAsync();
            }
            foreach (var resourceName in excludedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(0);
            }

            var trackedResourceNames = await GetActualResourceNamesAsync(replicaRows);
            foreach (var resourceName in visibleNotStartedResources)
            {
                trackedResourceNames.UnionWith(await GetActualResourceNamesAsync(GetRowsByDisplayName(page, resourceName)));
            }

            var filterTrigger = page.GetByRole(
                AriaRole.Button,
                new() { Name = Resources.ControlsStrings.ChartContainerFiltersHeader, Exact = true });
            await filterTrigger.ClickAsync();
            var filter = page.GetByRole(
                AriaRole.Group,
                new() { Name = Resources.ControlsStrings.ChartContainerFiltersHeader, Exact = true });
            await Assertions.Expect(filter).ToBeVisibleAsync();
            var slicesHeader = filter.GetByRole(
                AriaRole.Button,
                new() { Name = Resources.Resources.ResourceSlicesHeader });
            await Assertions.Expect(slicesHeader).ToBeVisibleAsync();
            await slicesHeader.ClickAsync();
            var slices = slicesHeader.Locator("xpath=..");
            await Assertions.Expect(slices.GetByRole(AriaRole.Checkbox)).ToHaveCountAsync(4);
            await Assertions.Expect(slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = Resources.ControlsStrings.LabelAll, Exact = true })).ToBeCheckedAsync();
            await Assertions.Expect(slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = FrontendGroup, Exact = true })).ToBeCheckedAsync();
            await Assertions.Expect(slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = BackendGroup, Exact = true })).ToBeCheckedAsync();
            await Assertions.Expect(slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = Resources.Resources.ResourceSlicesUngrouped, Exact = true })).ToBeCheckedAsync();
            var showHidden = filter.GetByRole(
                AriaRole.Checkbox,
                new() { Name = Resources.ControlsStrings.ShowHiddenResources, Exact = true });
            await showHidden.CheckAsync();
            await filterTrigger.ClickAsync();

            foreach (var resourceName in excludedResources)
            {
                var row = GetRowsByDisplayName(page, resourceName);
                await Assertions.Expect(row).ToHaveCountAsync(1);
                await Assertions.Expect(row).ToHaveClassAsync(new Regex("resource-row-out-of-slice"));
                await Assertions.Expect(row).ToContainTextAsync(Resources.Resources.ResourceSlicesNotInSelected);
                await Assertions.Expect(DashboardResourceAssertions.RowState(row, "Not started")).ToBeVisibleAsync();
                trackedResourceNames.UnionWith(await GetActualResourceNamesAsync(row));
            }
            Assert.Equal(9, trackedResourceNames.Count);
            var initialStates = await GetResourceStatesAsync(page, trackedResourceNames);

            await filterTrigger.ClickAsync();
            await showHidden.UncheckAsync();
            await Assertions.Expect(showHidden).Not.ToBeCheckedAsync();
            await filterTrigger.ClickAsync();
            foreach (var resourceName in excludedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(0);
            }

            var firstReplicaRow = replicaRows.First;
            var firstReplicaName = await firstReplicaRow.GetAttributeAsync("data-resource-name");
            Assert.False(string.IsNullOrEmpty(firstReplicaName));
            await firstReplicaRow.Locator(".resource-row-link").ClickAsync();
            await Assertions.Expect(page.Locator("h1.resource-title")).ToHaveTextAsync(firstReplicaName);
            await page.Locator("#tab-Overview").ClickAsync();
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesEffectiveMembership, FrontendGroup);
            await AssertOverviewPropertyAbsentAsync(page, Resources.Resources.ResourceSlicesInheritedFrom);
            await AssertOverviewPropertyAbsentAsync(page, Resources.Resources.ResourceSlicesExplicitStart);

            var statusGroup = page.Locator("[aria-labelledby='overview-status-title'] .slice-value").First;
            var propertiesCard = page.Locator("[aria-labelledby='overview-properties-title']");
            var expandProperties = propertiesCard.Locator(".overview-show-more[aria-expanded='false']");
            if (await expandProperties.IsVisibleAsync())
            {
                await expandProperties.ClickAsync();
            }
            var propertiesGroup = propertiesCard.Locator(".slice-value").First;
            const string visibleMembers = "frontend-child, frontend-replica, orderprocessor";
            await Assertions.Expect(statusGroup).ToHaveAttributeAsync("data-tooltip", visibleMembers);
            await Assertions.Expect(propertiesGroup).ToHaveAttributeAsync("data-tooltip", visibleMembers);
            await Assertions.Expect(page.Locator(".resource-content")).Not.ToHaveAttributeAsync("inert", "");
            await page.Mouse.MoveAsync(1, 1);
            await page.Keyboard.PressAsync("Tab");
            await statusGroup.FocusAsync();
            await Assertions.Expect(statusGroup).ToBeFocusedAsync();
            var tooltip = page.Locator("aspire-tooltip-provider fluent-tooltip[aria-hidden='false']");
            await Assertions.Expect(tooltip).ToHaveTextAsync(visibleMembers);
            await page.Mouse.MoveAsync(1, 1);
            await statusGroup.HoverAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(visibleMembers);
            await page.ScreenshotAsync(new() { Path = Path.Combine(AppContext.BaseDirectory, "slices-overview.png"), FullPage = true });

            await filterTrigger.ClickAsync();
            await showHidden.CheckAsync();
            await filterTrigger.ClickAsync();
            const string allMembers = "frontend-child, frontend-replica, frontend-replica-rebuilder, orderprocessor, orderprocessor-rebuilder";
            await Assertions.Expect(statusGroup).ToHaveAttributeAsync("data-tooltip", allMembers);
            await Assertions.Expect(propertiesGroup).ToHaveAttributeAsync("data-tooltip", allMembers);
            await filterTrigger.ClickAsync();
            await showHidden.UncheckAsync();
            await filterTrigger.ClickAsync();
            await Assertions.Expect(statusGroup).ToHaveAttributeAsync("data-tooltip", visibleMembers);

            await OpenResourceAsync(page, ChildResourceName);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesEffectiveMembership, FrontendGroup);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesInheritedFrom, ReplicaResourceName);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesExplicitStart, Resources.Resources.ResourceSlicesYes);

            var exclusionDescription = string.Format(
                CultureInfo.CurrentCulture, Resources.Columns.StateColumnResourceNotInSlice, FrontendGroup);
            await filterTrigger.ClickAsync();
            await showHidden.CheckAsync();
            await filterTrigger.ClickAsync();
            await OpenResourceAsync(page, ReferencedResourceName);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesEffectiveMembership, Resources.Resources.ResourceSlicesUngrouped);
            await AssertOverviewPropertyAbsentAsync(page, Resources.Resources.ResourceSlicesInheritedFrom);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesExplicitStart, Resources.Resources.ResourceSlicesYes);
            await AssertOverviewPropertyAsync(page, Resources.ControlsStrings.ResourceDetailsStateDescriptionHeader, exclusionDescription);

            await OpenResourceAsync(page, BackendResourceName);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesEffectiveMembership, BackendGroup);
            await AssertOverviewPropertyAbsentAsync(page, Resources.Resources.ResourceSlicesExplicitStart);
            await AssertOverviewPropertyAsync(page, Resources.ControlsStrings.ResourceDetailsStateDescriptionHeader, exclusionDescription);

            await OpenResourceAsync(page, DeferredResourceName);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesEffectiveMembership, Resources.Resources.ResourceSlicesUngrouped);
            await AssertOverviewPropertyAsync(page, Resources.Resources.ResourceSlicesExplicitStart, Resources.Resources.ResourceSlicesYes);
            await AssertOverviewPropertyAsync(
                page,
                Resources.ControlsStrings.ResourceDetailsStateDescriptionHeader,
                string.Format(CultureInfo.CurrentCulture, Resources.Columns.StateColumnResourceNotInSliceDeferred, FrontendGroup));
            var stateDetails = page.Locator("[aria-labelledby='overview-status-title'] .slice-value").First;
            await Assertions.Expect(stateDetails).ToHaveTextAsync(FrontendGroup);
            await Assertions.Expect(stateDetails).ToHaveAttributeAsync("data-tooltip", allMembers);
            await Assertions.Expect(stateDetails).ToHaveAccessibleDescriptionAsync(allMembers);

            await OpenResourceAsync(page, ChildResourceName);
            await filterTrigger.ClickAsync();
            await Assertions.Expect(filter).ToBeVisibleAsync();
            await Assertions.Expect(slicesHeader).ToHaveAttributeAsync("aria-expanded", "true");
            await Assertions.Expect(showHidden).ToBeCheckedAsync();
            await slices.GetByRole(AriaRole.Checkbox, new() { Name = BackendGroup, Exact = true }).UncheckAsync();
            await Assertions.Expect(GetRowsByDisplayName(page, BackendResourceName)).ToHaveCountAsync(0);
            await Assertions.Expect(GetRowsByDisplayName(page, ReferencedResourceName)).ToHaveCountAsync(1);
            await slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = Resources.Resources.ResourceSlicesUngrouped, Exact = true }).UncheckAsync();

            await Assertions.Expect(GetRowsByDisplayName(page, ReplicaResourceName)).ToHaveCountAsync(2);
            await Assertions.Expect(GetRowsByDisplayName(page, ChildResourceName)).ToHaveCountAsync(1);
            await Assertions.Expect(GetRowsByDisplayName(page, BlockedResourceName)).ToHaveCountAsync(1);
            foreach (var resourceName in excludedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(0);
            }

            await slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = FrontendGroup, Exact = true }).UncheckAsync();
            await Assertions.Expect(GetRowsByDisplayName(page, ReplicaResourceName)).ToHaveCountAsync(0);
            await Assertions.Expect(GetRowsByDisplayName(page, ChildResourceName)).ToHaveCountAsync(0);
            await Assertions.Expect(GetRowsByDisplayName(page, BlockedResourceName)).ToHaveCountAsync(0);

            await filter.GetByRole(
                AriaRole.Button,
                new() { Name = Resources.Layout.ResourcePaneFilterReset, Exact = true }).ClickAsync();
            await Assertions.Expect(showHidden).Not.ToBeCheckedAsync();
            await Assertions.Expect(slices.GetByRole(
                AriaRole.Checkbox,
                new() { Name = Resources.ControlsStrings.LabelAll, Exact = true })).ToBeCheckedAsync();
            await Assertions.Expect(GetRowsByDisplayName(page, ReplicaResourceName)).ToHaveCountAsync(2);
            foreach (var resourceName in visibleNotStartedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(1);
            }
            foreach (var resourceName in excludedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(0);
            }

            await showHidden.CheckAsync();
            foreach (var resourceName in excludedResources)
            {
                await Assertions.Expect(GetRowsByDisplayName(page, resourceName)).ToHaveCountAsync(1);
            }
            await filterTrigger.ClickAsync();
            var finalStates = await GetResourceStatesAsync(page, trackedResourceNames);
            Assert.Equal(
                initialStates.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                finalStates.OrderBy(pair => pair.Key, StringComparer.Ordinal));
            Assert.False(File.Exists(buildMarkerPath), "Filtering the Dashboard built the deferred project.");
            Assert.Equal(0, Volatile.Read(ref argumentCallbackCount));
            Assert.Equal(0, Volatile.Read(ref environmentCallbackCount));

            await filterTrigger.ClickAsync();
            await showHidden.UncheckAsync();
            await filterTrigger.ClickAsync();
            await OpenResourceAsync(page, BlockedResourceName);
            var startBlockedResource = page.Locator(".overview-status-actions .resource-actions > fluent-button").First;
            await Assertions.Expect(startBlockedResource).ToBeVisibleAsync();
            await startBlockedResource.ClickAsync();
            await AssertOverviewPropertyAsync(
                page,
                Resources.Resources.ResourcesDetailsStateProperty,
                string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.Columns.StateColumnResourceWaitingSliceBlockerNotInSlice,
                    BlockerResourceName));
            var blockerSection = page.Locator(".overview-slice-blocker");
            await Assertions.Expect(blockerSection.GetByRole(
                AriaRole.Heading,
                new() { Name = Resources.Resources.ResourceOverviewSliceBlockerTitle, Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(blockerSection).ToContainTextAsync(BlockedResourceName);
            await Assertions.Expect(blockerSection).ToContainTextAsync(BlockerResourceName);
            var startBlocker = blockerSection.GetByRole(
                AriaRole.Button,
                new()
                {
                    Name = string.Format(
                        CultureInfo.CurrentCulture,
                        Resources.Resources.ResourceOverviewSliceBlockerStartAction,
                        BlockerResourceName),
                    Exact = true
                });
            await Assertions.Expect(startBlocker).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(AppContext.BaseDirectory, "slices-blocker-waiting.png"), FullPage = true });
            await startBlocker.ClickAsync();
            await filterTrigger.ClickAsync();
            await showHidden.CheckAsync();
            await filterTrigger.ClickAsync();
            await Assertions.Expect(DashboardResourceAssertions.RowState(
                GetRowsByDisplayName(page, BlockerResourceName),
                "Running")).ToBeVisibleAsync(new() { Timeout = TestConstants.LongTimeoutDuration });
            await Assertions.Expect(DashboardResourceAssertions.RowState(
                GetRowsByDisplayName(page, BlockedResourceName),
                "Running")).ToBeVisibleAsync(new() { Timeout = TestConstants.LongTimeoutDuration });
            var startedResourceNames = await GetActualResourceNamesAsync(GetRowsByDisplayName(page, BlockerResourceName));
            startedResourceNames.UnionWith(await GetActualResourceNamesAsync(GetRowsByDisplayName(page, BlockedResourceName)));
            Assert.Equal(2, startedResourceNames.Count);
            var resumedStates = await GetResourceStatesAsync(page, trackedResourceNames);
            Assert.Equal(
                initialStates.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
                    (pair.Key, State: startedResourceNames.Contains(pair.Key) ? "Running" : pair.Value)),
                resumedStates.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, State: pair.Value)));
            Assert.False(File.Exists(buildMarkerPath), "Starting the blocker built the unrelated deferred project.");
            Assert.Equal(0, Volatile.Read(ref argumentCallbackCount));
            Assert.Equal(0, Volatile.Read(ref environmentCallbackCount));
            await page.ScreenshotAsync(new() { Path = Path.Combine(AppContext.BaseDirectory, "slices-blocker-running.png"), FullPage = true });

            var backendName = Assert.Single(await GetActualResourceNamesAsync(GetRowsByDisplayName(page, BackendResourceName)));
            await context.AddCookiesAsync([new Cookie
            {
                Name = "Aspire_Dashboard_Experience",
                Value = "legacy",
                Url = dashboardUri.GetLeftPart(UriPartial.Authority)
            }]);
            // A new tab keeps authentication but does not inherit the modern page's Show hidden setting.
            var legacyPage = await context.NewPageAsync();
            await legacyPage.SetViewportSizeAsync(1440, 900);
            await legacyPage.GotoAsync("/legacy/resources");
            var legacyRows = legacyPage.Locator(".main-grid [role='row'].resource-row");
            await Assertions.Expect(legacyRows.Filter(new()
            {
                Has = legacyPage.GetByText(ChildResourceName, new() { Exact = true })
            })).ToBeVisibleAsync();
            var legacyRow = legacyRows.Filter(new()
            {
                Has = legacyPage.GetByText(BackendResourceName, new() { Exact = true })
            });
            await Assertions.Expect(legacyRow).ToHaveCountAsync(0);
            await legacyPage.GotoAsync($"/legacy/resources?resource={Uri.EscapeDataString(backendName)}");
            await Assertions.Expect(legacyRow).ToBeVisibleAsync();
            await Assertions.Expect(legacyRow).ToContainTextAsync(Resources.Resources.ResourceSlicesNotInSelected);
            await legacyPage.GetByRole(AriaRole.Button, new() { Name = Resources.ControlsStrings.SummaryDetailsViewCloseView, Exact = true }).ClickAsync();
            await Assertions.Expect(legacyRow).ToHaveCountAsync(0);
        }
    }

    private static ILocator GetRowsByDisplayName(IPage page, string resourceName)
    {
        // DCP appends an instance suffix to replicas, but the separate rebuilder is not a replica.
        var replicaSuffix = resourceName == ReplicaResourceName ? "(?:-(?!rebuilder$).+)?" : string.Empty;
        var name = page.Locator(".resource-row-name")
            .Filter(new() { HasTextRegex = new Regex($"^{Regex.Escape(resourceName)}{replicaSuffix}$") });
        return page.Locator(".resource-row[data-resource-name]").Filter(new() { Has = name });
    }

    private static async Task<HashSet<string>> GetActualResourceNamesAsync(ILocator rows)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await rows.AllAsync())
        {
            var name = await row.GetAttributeAsync("data-resource-name");
            Assert.False(string.IsNullOrEmpty(name));
            names.Add(name);
        }

        return names;
    }

    private static async Task<Dictionary<string, string>> GetResourceStatesAsync(
        IPage page,
        IReadOnlySet<string> trackedResourceNames)
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in await page.Locator(".resource-row[data-resource-name]").AllAsync())
        {
            var name = await row.GetAttributeAsync("data-resource-name");
            if (name is null || !trackedResourceNames.Contains(name))
            {
                continue;
            }

            var state = await DashboardResourceAssertions.GetRowStateAsync(row);
            Assert.False(string.IsNullOrEmpty(state));
            states.Add(name, state);
        }

        Assert.Equal(trackedResourceNames.Count, states.Count);
        return states;
    }

    private static async Task OpenResourceAsync(IPage page, string resourceName)
    {
        var row = GetRowsByDisplayName(page, resourceName);
        await Assertions.Expect(row).ToHaveCountAsync(1);
        await row.Locator(".resource-row-link").ClickAsync();
        await Assertions.Expect(page.Locator("h1.resource-title")).ToHaveTextAsync(resourceName);
        await page.Locator("#tab-Overview").ClickAsync();
    }

    private static async Task AssertOverviewPropertyAsync(IPage page, string label, string expectedValue)
    {
        var property = GetOverviewProperty(page, label);
        await Assertions.Expect(property.GetByText(expectedValue, new() { Exact = true })).ToBeVisibleAsync();
    }

    private static async Task AssertOverviewPropertyAbsentAsync(IPage page, string label)
    {
        await Assertions.Expect(GetOverviewProperty(page, label)).ToHaveCountAsync(0);
    }

    private static ILocator GetOverviewProperty(IPage page, string label) =>
        page.Locator("[aria-labelledby='overview-status-title']")
            .GetByText(label, new() { Exact = true })
            .Locator("xpath=ancestor::tr[1]");

    private static void CopyFixtureToWorkspace(string workspacePath)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Slices");

        foreach (var directory in Directory.EnumerateDirectories(fixturePath, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(workspacePath, Path.GetRelativePath(fixturePath, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(fixturePath, "*", SearchOption.AllDirectories))
        {
            var destinationPath = Path.Combine(workspacePath, Path.GetRelativePath(fixturePath, file));
            File.Copy(file, destinationPath);
        }
    }

    private sealed class ChildExecutableResource(string name, IResource parent, string workingDirectory)
        : ExecutableResource(name, "dotnet", workingDirectory), IResourceWithParent
    {
        public IResource Parent { get; } = parent;
    }
}
