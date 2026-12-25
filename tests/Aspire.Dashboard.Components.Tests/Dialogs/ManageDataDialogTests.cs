// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using AngleSharp.Dom;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ManageData;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[UseCulture("en-US")]
public sealed class ManageDataDialogTests : DashboardTestContext
{
    [Theory]
    [InlineData("/resources", true)]
    [InlineData("/legacy/resources", false)]
    public void Render_PersistentContainerIndicatorMatchesExperience(string location, bool modern)
    {
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        SetupManageDataDialogServices(new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("persistent", properties: new()
                {
                    [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString("Persistent"), false, null, 0, null, false)
                }),
                ModelTestHelpers.CreateResource("ordinary")
            ], resourceChannelProvider: () => channel));
        Services.GetRequiredService<NavigationManager>().NavigateTo(location);
        var cut = Render<ManageDataDialog>(p => p.Add(p => p.Virtualize, false));

        cut.WaitForAssertion(() =>
        {
            var names = cut.FindComponents<ResourceNameDisplay>();
            Assert.Equal(2, names.Count);
            var persistent = names.Single(name => name.Instance.Resource.Name == "persistent");
            var ordinary = names.Single(name => name.Instance.Resource.Name == "ordinary");
            Assert.Equal(modern ? 1 : 0, persistent.FindAll(".persistent-container-badge").Count);
            Assert.Equal(modern ? 0 : 1, persistent.FindAll(".persistent-container-icon").Count);
            Assert.Empty(ordinary.FindAll(".persistent-container-badge, .persistent-container-icon"));
        });
    }

    [Fact]
    public async Task Render_SelectionControlsExposeAccessibleNamesCheckboxRoleAndState()
    {
        var basketResource = ModelTestHelpers.CreateResource(
            resourceName: "basket",
            displayName: "Basket service",
            state: KnownResourceState.Running);
        var catalogResource = ModelTestHelpers.CreateResource(
            resourceName: "catalog",
            displayName: "Catalog service",
            state: KnownResourceState.Running);
        var resourcesChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            initialResources: [basketResource, catalogResource],
            resourceChannelProvider: () => resourcesChannel);
        SetupManageDataDialogServices(dashboardClient);

        var cut = Render<ManageDataDialog>(parameters => parameters.Add(dialog => dialog.Virtualize, false));
        Assert.Single(cut.FindComponents<FluentDialogBody>());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(JSInterop.Invocations, invocation => invocation.Identifier == "initializeIconCheckboxKeyboard");
            AssertSelectionCheckboxCount(cut, 3);
            AssertSelectionCheckbox(cut, "All data", "true");
            AssertSelectionCheckbox(cut, "Basket service", "true");
            AssertSelectionCheckbox(cut, "Catalog service", "true");
            AssertSelectionCheckboxesHaveNoActionLabels(cut);
            AssertNoButtonHasAccessibleName(cut, "Name");
        });

        await ClickSelectionCheckboxAsync(cut, "Basket service", "true");

        cut.WaitForAssertion(() =>
        {
            AssertSelectionCheckboxCount(cut, 3);
            AssertSelectionCheckbox(cut, "All data", "mixed");
            AssertSelectionCheckbox(cut, "Basket service", "false");
            AssertSelectionCheckbox(cut, "Catalog service", "true");
        });

        await ClickSelectionCheckboxAsync(cut, "Basket service", "false");

        cut.WaitForAssertion(() =>
        {
            AssertSelectionCheckboxCount(cut, 3);
            AssertSelectionCheckbox(cut, "All data", "true");
            AssertSelectionCheckbox(cut, "Basket service", "true");
            AssertSelectionCheckbox(cut, "Catalog service", "true");
        });

        await ExpandResourceRowsAsync(cut, expectedCount: 2);

        cut.WaitForAssertion(() =>
        {
            AssertAllSelectionControlsSelected(cut);
            AssertNoSelectionCheckboxHasAccessibleName(cut, "Console logs");
            AssertNoButtonHasAccessibleName(cut, "Name");
        });

        await ClickSelectionCheckboxAsync(cut, "Console logs for Basket service", "true");

        cut.WaitForAssertion(() =>
        {
            AssertSelectionCheckboxCount(cut, 7);
            AssertSelectionCheckbox(cut, "All data", "mixed");
            AssertSelectionCheckbox(cut, "Basket service", "mixed");
            AssertSelectionCheckbox(cut, "Catalog service", "true");
            AssertSelectionCheckbox(cut, "Resource for Basket service", "true");
            AssertSelectionCheckbox(cut, "Console logs for Basket service", "false");
            AssertSelectionCheckbox(cut, "Resource for Catalog service", "true");
            AssertSelectionCheckbox(cut, "Console logs for Catalog service", "true");
            AssertSelectionCheckboxesHaveNoActionLabels(cut);
            AssertNoSelectionCheckboxHasAccessibleName(cut, "Console logs");
            AssertNoButtonHasAccessibleName(cut, "Name");
        });

        await ClickSelectionCheckboxAsync(cut, "All data", "mixed");

        cut.WaitForAssertion(() =>
        {
            AssertAllSelectionControlsSelected(cut);
            AssertNoSelectionCheckboxHasAccessibleName(cut, "Console logs");
            AssertNoButtonHasAccessibleName(cut, "Name");
        });

        await ClickSelectionCheckboxAsync(cut, "All data", "true");

        cut.WaitForAssertion(() =>
        {
            AssertSelectionCheckboxCount(cut, 7);
            AssertSelectionCheckbox(cut, "All data", "false");
            AssertSelectionCheckbox(cut, "Basket service", "false");
            AssertSelectionCheckbox(cut, "Catalog service", "false");
            AssertSelectionCheckbox(cut, "Resource for Basket service", "false");
            AssertSelectionCheckbox(cut, "Console logs for Basket service", "false");
            AssertSelectionCheckbox(cut, "Resource for Catalog service", "false");
            AssertSelectionCheckbox(cut, "Console logs for Catalog service", "false");
            AssertSelectionCheckboxesHaveNoActionLabels(cut);
            AssertNoSelectionCheckboxHasAccessibleName(cut, "Console logs");
            AssertNoButtonHasAccessibleName(cut, "Name");
        });
    }

    [Fact]
    public async Task IconCheckbox_CompletesKeyboardInitializationAndCleansUpOnDispose()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        SetupIconCheckboxJs();

        Render<IconCheckbox>(parameters => parameters
            .Add(p => p.CheckState, IconCheckboxState.Checked)
            .Add(p => p.AccessibleLabel, "All data"));

        await DisposeComponentsAsync();

        // Cleanup only runs after initialization completed, so this proves the setup returns a result
        // instead of leaving the invocation pending until bUnit faults it after DefaultWaitTimeout.
        Assert.Contains(JSInterop.Invocations, invocation => invocation.Identifier == "disposeIconCheckboxKeyboard");
    }

    [Fact]
    public async Task IconCheckbox_DoesNotInvokeClickWhenDisabled()
    {
        var clickCount = 0;
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        SetupIconCheckboxJs();

        var cut = Render<IconCheckbox>(parameters => parameters
            .Add(p => p.CheckState, IconCheckboxState.Checked)
            .Add(p => p.Disabled, true)
            .Add(p => p.AccessibleLabel, "All data")
            .Add(p => p.OnClick, () => clickCount++));

        var checkbox = cut.Find("[role='checkbox']");

        Assert.Equal("true", checkbox.GetAttribute("aria-disabled"));
        await cut.InvokeAsync(() => checkbox.Click());

        Assert.Equal(0, clickCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Render_ClearedSignals_PrunesSelectionsAndSupportsRemovingEmptyResource(bool dashboardClientIsReadOnly)
    {
        var dashboardClient = new TestDashboardClient(isEnabled: false, initialResources: [], isReadOnly: dashboardClientIsReadOnly);
        SetupManageDataDialogServices(dashboardClient);

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        var resourceKey = new ResourceKey("orphan", "instance");
        await repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: resourceKey.Name, instanceId: resourceKey.InstanceId),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("test-scope"),
                        LogRecords = { CreateLogRecord() }
                    }
                }
            }
        });
        var timestamp = DateTime.UnixEpoch;
        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: resourceKey.Name, instanceId: resourceKey.InstanceId),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope("test-scope"),
                        Spans = { CreateSpan(traceId: "trace", spanId: "span", startTime: timestamp, endTime: timestamp.AddSeconds(1)) }
                    }
                }
            }
        });

        var cut = Render<ManageDataDialog>(parameters => parameters.Add(dialog => dialog.Virtualize, false));

        cut.WaitForAssertion(() =>
        {
            Assert.Single(repository.GetResources());
            AssertSelectionCheckboxCount(cut, 2);
            AssertSelectionCheckbox(cut, "orphan", "true");
        });

        await ExpandResourceRowsAsync(cut, expectedCount: 1);
        cut.WaitForAssertion(() => AssertSelectionCheckbox(cut, "Structured logs for orphan", "true"));
        await ClickSelectionCheckboxAsync(cut, "Structured logs for orphan", "true");
        await ExpandResourceRowsAsync(cut, expectedCount: 1);

        await repository.ClearTracesAsync(resourceKey);

        cut.WaitForAssertion(() =>
        {
            AssertNoButtonHasAccessibleName(cut, "Traces");
            AssertSelectionCheckbox(cut, "orphan", "false");
            AssertButtonDisabled(cut, "Export selected", expectedDisabled: true);
            AssertButtonDisabled(cut, "Remove selected", expectedDisabled: true);
        });

        await repository.ClearStructuredLogsAsync(resourceKey);

        cut.WaitForAssertion(() =>
        {
            Assert.Single(repository.GetResources());
            AssertSelectionCheckboxCount(cut, 2);
            AssertSelectionCheckbox(cut, "orphan", "false");
            AssertNoButtonHasAccessibleName(cut, "Structured logs");
            Assert.Single(cut.FindAll(".empty-data"));
            AssertButtonDisabled(cut, "Export selected", expectedDisabled: true);
            AssertButtonDisabled(cut, "Remove selected", expectedDisabled: true);
        });

        await cut.InvokeAsync(() => cut.Find(".empty-data").Click());
        cut.WaitForAssertion(() =>
        {
            AssertSelectionCheckbox(cut, "orphan", "true");
            AssertButtonDisabled(cut, "Export selected", expectedDisabled: true);
            AssertButtonDisabled(cut, "Remove selected", expectedDisabled: false);
        });

        cut.Find("fluent-button[aria-label='Remove selected']").Click();

        cut.WaitForAssertion(() => Assert.Empty(repository.GetResources()));
    }

    [Fact]
    public void RemoveSelected_ConsoleLogs_ClearsPersistenceAndUpdatesFilter()
    {
        var resource = ModelTestHelpers.CreateResource(
            resourceName: "api",
            displayName: "API service",
            state: KnownResourceState.Running);
        var resourcesChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            initialResources: [resource],
            resourceChannelProvider: () => resourcesChannel);
        SetupManageDataDialogServices(dashboardClient);

        var cut = Render<ManageDataDialog>();
        cut.WaitForAssertion(() => AssertButtonDisabled(cut, "Remove selected", expectedDisabled: false));

        cut.Find("fluent-button[aria-label='Remove selected']").Click();

        cut.WaitForAssertion(() =>
        {
            var clearedConsoleLogs = Assert.Single(dashboardClient.ClearedConsoleLogs);
            Assert.Collection(
                clearedConsoleLogs.ResourceNames,
                resourceName => Assert.Equal("api", resourceName));
            Assert.Equal(clearedConsoleLogs.ClearDate, Services.GetRequiredService<ConsoleLogsManager>().GetFilterDate("api"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveSelected_AmbiguousTelemetryName_KeepsTelemetryThatIsNotShown(bool appResourceAddedWhileOpen)
    {
        // Both telemetry resources have the composite name "api-a-1", so neither is matched to the app resource.
        var appResource = ModelTestHelpers.CreateResource(resourceName: "api-a-1", state: KnownResourceState.Running);
        var otherResource = ModelTestHelpers.CreateResource(resourceName: "other", state: KnownResourceState.Running);
        var resourcesChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            initialResources: appResourceAddedWhileOpen ? [otherResource] : [appResource, otherResource],
            resourceChannelProvider: () => resourcesChannel);
        SetupManageDataDialogServices(dashboardClient);
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync("api-a", "1");
        await AddLogAsync("api", "a-1");

        var cut = Render<ManageDataDialog>(parameters => parameters.Add(dialog => dialog.Virtualize, false));
        cut.WaitForAssertion(() => AssertButtonDisabled(cut, "Remove selected", expectedDisabled: false));
        await ExpandResourceRowsAsync(cut, expectedCount: 2);
        if (appResourceAddedWhileOpen)
        {
            // Without the app resource, the logs are shown and selected.
            cut.WaitForAssertion(() => Assert.Contains("Structured logs", cut.Markup));
            await resourcesChannel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, appResource)]);
        }
        cut.WaitForAssertion(() => Assert.DoesNotContain("Structured logs", cut.Markup));

        await cut.Find("fluent-button[aria-label='Remove selected']").ClickAsync();

        // Console logs are cleared after telemetry.
        cut.WaitForAssertion(() => Assert.Single(dashboardClient.ClearedConsoleLogs));
        Assert.Equal(2, repository.GetResources().Count(resource => resource.HasLogs));

        Task AddLogAsync(string name, string instanceId) => repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: name, instanceId: instanceId),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope("test-scope"), LogRecords = { CreateLogRecord() } } }
            }
        });
    }

    private void SetupManageDataDialogServices(TestDashboardClient dashboardClient)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        Services.AddOptions<DashboardOptions>().Configure(options => options.UI.DisableImport = true);
        Services.AddSingleton<IDashboardClient>(dashboardClient);
        Services.AddSingleton<IconResolver>();
        Services.AddSingleton<ConsoleLogsManager>();
        Services.AddScoped<ConsoleLogsFetcher>();
        Services.AddScoped<TelemetryExportService>();
        Services.AddSingleton<DashboardActivitySource>();
        Services.AddSingleton<TelemetryImportService>();

        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);

        SetupIconCheckboxJs();
    }

    private void SetupIconCheckboxJs()
    {
        var module = JSInterop.SetupModule("./Components/Controls/IconCheckbox.razor.js");
        module.SetupVoid("initializeIconCheckboxKeyboard", _ => true).SetVoidResult();
        module.SetupVoid("disposeIconCheckboxKeyboard", _ => true).SetVoidResult();
    }

    private static async Task ExpandResourceRowsAsync(IRenderedComponent<ManageDataDialog> cut, int expectedCount)
    {
        for (var i = 0; i < expectedCount; i++)
        {
            await cut.InvokeAsync(() =>
            {
                var toggleButtons = cut.FindAll("fluent-button[aria-label='Toggle nesting']");

                Assert.Equal(expectedCount, toggleButtons.Count);

                toggleButtons[i].Click();
            });
        }
    }

    private static void AssertAllSelectionControlsSelected(IRenderedComponent<ManageDataDialog> cut)
    {
        AssertSelectionCheckboxCount(cut, 7);
        AssertSelectionCheckbox(cut, "All data", "true");
        AssertSelectionCheckbox(cut, "Basket service", "true");
        AssertSelectionCheckbox(cut, "Catalog service", "true");
        AssertSelectionCheckbox(cut, "Resource for Basket service", "true");
        AssertSelectionCheckbox(cut, "Console logs for Basket service", "true");
        AssertSelectionCheckbox(cut, "Resource for Catalog service", "true");
        AssertSelectionCheckbox(cut, "Console logs for Catalog service", "true");
        AssertSelectionCheckboxesHaveNoActionLabels(cut);
    }

    private static IElement AssertSelectionCheckbox(IRenderedComponent<ManageDataDialog> cut, string accessibleName, string ariaChecked)
    {
        var checkbox = Assert.Single(GetSelectionCheckboxes(cut), checkbox => ElementHasAccessibleName(checkbox, accessibleName));

        Assert.Equal("span", checkbox.LocalName);
        Assert.Equal("checkbox", checkbox.GetAttribute("role"));
        Assert.Equal(ariaChecked, checkbox.GetAttribute("aria-checked"));
        Assert.Equal("0", checkbox.GetAttribute("tabindex"));
        Assert.Empty(checkbox.QuerySelectorAll("fluent-button"));

        return checkbox;
    }

    private static void AssertSelectionCheckboxCount(IRenderedComponent<ManageDataDialog> cut, int expectedCount)
    {
        Assert.Empty(cut.FindAll("fluent-button[role='checkbox']"));
        Assert.Equal(expectedCount, GetSelectionCheckboxes(cut).Count);
    }

    private static void AssertSelectionCheckboxesHaveNoActionLabels(IRenderedComponent<ManageDataDialog> cut)
    {
        Assert.DoesNotContain(GetSelectionCheckboxes(cut), checkbox =>
        {
            var accessibleName = checkbox.GetAttribute("aria-label");

            return accessibleName is not null &&
                (accessibleName.StartsWith("Select ", StringComparison.Ordinal) ||
                 accessibleName.StartsWith("Deselect ", StringComparison.Ordinal));
        });
    }

    private static void AssertNoSelectionCheckboxHasAccessibleName(IRenderedComponent<ManageDataDialog> cut, string accessibleName) =>
        Assert.DoesNotContain(GetSelectionCheckboxes(cut), checkbox => ElementHasAccessibleName(checkbox, accessibleName));

    private static void AssertNoButtonHasAccessibleName(IRenderedComponent<ManageDataDialog> cut, string accessibleName) =>
        Assert.DoesNotContain(
            cut.FindAll("fluent-button"),
            element =>
                string.Equals(element.GetAttribute("data-tooltip"), accessibleName, StringComparison.Ordinal) ||
                string.Equals(element.GetAttribute("aria-label"), accessibleName, StringComparison.Ordinal));

    private static void AssertButtonDisabled(IRenderedComponent<ManageDataDialog> cut, string accessibleName, bool expectedDisabled)
    {
        var button = cut.Find($"fluent-button[aria-label='{accessibleName}']");

        Assert.Equal(expectedDisabled, button.HasAttribute("disabled"));
    }

    private static bool ElementHasAccessibleName(IElement element, string accessibleName) =>
        string.Equals(element.GetAttribute("data-tooltip"), accessibleName, StringComparison.Ordinal) &&
        string.Equals(element.GetAttribute("aria-label"), accessibleName, StringComparison.Ordinal);

    private static Task ClickSelectionCheckboxAsync(IRenderedComponent<ManageDataDialog> cut, string accessibleName, string ariaChecked) =>
        cut.InvokeAsync(() => AssertSelectionCheckbox(cut, accessibleName, ariaChecked).Click());

    private static IReadOnlyList<IElement> GetSelectionCheckboxes(IRenderedComponent<ManageDataDialog> cut)
    {
        return cut.FindComponent<FluentDataGrid<ManageDataGridItem>>().FindAll("[role='checkbox']");
    }
}
