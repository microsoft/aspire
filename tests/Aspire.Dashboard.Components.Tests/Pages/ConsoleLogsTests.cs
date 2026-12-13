// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Shared.ConsoleLogs;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Logs.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public partial class ConsoleLogsTests : DashboardTestContext
{
    private readonly ITestOutputHelper _testOutputHelper;

    public ConsoleLogsTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [Fact]
    public async Task TelemetryOnlySource_WhenDiscovered_ShowsNamedMessageInsteadOfEmptyLogViewer()
    {
        var viewport = CreateViewport(isDesktop: true);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource(resourceName: "api", state: KnownResourceState.Running)],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        SetupConsoleLogsServices(dashboardClient);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, dashboardClient);

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("browser"));
        var layout = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        layout.WaitForAssertion(() => Assert.True(layout.Instance.IsLoaded));

        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "browser");
            builder.Add(p => p.ResourcesLayout, layout.Instance);
            builder.AddCascadingValue(viewport);
        });
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<LogViewer>()));

        var telemetryResource = CreateResource(name: "browser");
        telemetryResource.Attributes.Remove(telemetryResource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        await Services.GetRequiredService<SqliteTelemetryRepository>().AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = telemetryResource,
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord() } } }
            }
        ]);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("No console logs for browser", cut.Find(".aspire-page-empty-content .aspire-empty-message").TextContent.Trim());
            Assert.Empty(cut.FindComponents<LogViewer>());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParameterSelection_ShowsUnavailableMessageWithoutSubscribing(bool multipleParameters)
    {
        var viewport = CreateViewport(isDesktop: true);
        string[] parameterNames = multipleParameters ? ["key", "theme"] : ["key"];
        var subscribedResources = new ConcurrentBag<string>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            initialResources: [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                .. parameterNames.Select(name => ModelTestHelpers.CreateResource(name, resourceType: KnownResourceTypes.Parameter))
            ],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>(),
            consoleLogsChannelProvider: name =>
            {
                subscribedResources.Add(name);
                return Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
            });
        SetupConsoleLogsServices(dashboardClient);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, dashboardClient);
        var url = multipleParameters
            ? DashboardUrls.AddResourceSelection(DashboardUrls.ConsoleLogsUrl(), parameterNames)
            : DashboardUrls.ConsoleLogsUrl("key");
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var layout = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        layout.WaitForAssertion(() => Assert.True(layout.Instance.IsParameterOnlySelection));

        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, multipleParameters ? null : "key");
            builder.Add(p => p.ResourcesLayout, layout.Instance);
            builder.AddCascadingValue(viewport);
        });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("No console logs for parameters", cut.Find(".aspire-page-empty-content .aspire-empty-message").TextContent.Trim());
            Assert.Empty(cut.FindComponents<LogViewer>());
        });
        Assert.Empty(subscribedResources);
    }

    [Fact]
    public async Task NoResourceName_SingleResource_RedirectToResource()
    {
        // Arrange
        ILogger logger = null!;
        var subscribedResourceNamesChannel = Channel.CreateUnbounded<string>();
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                logger.LogInformation($"Requesting logs for: {name}");
                subscribedResourceNamesChannel.Writer.TryWrite(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();

        var navigationManager = Services.GetRequiredService<NavigationManager>();

        var targetLocationTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var changeHandler = navigationManager.RegisterLocationChangingHandler(c =>
        {
            targetLocationTcs.SetResult(c.TargetLocation);
            return ValueTask.CompletedTask;
        });

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act 1
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert 1
        Assert.Equal("/consolelogs/resource/test-resource", await targetLocationTcs.Task.DefaultTimeout());
    }

    [Fact]
    public async Task ResourceName_SubscribeOnLoadAndChange_SubscribeConsoleLogsOnce()
    {
        // Arrange
        ILogger logger = null!;
        var subscribedResourceNamesChannel = Channel.CreateUnbounded<string>();
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var testResource2 = ModelTestHelpers.CreateResource(resourceName: "test-resource2", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                logger.LogInformation($"Requesting logs for: {name}");
                subscribedResourceNamesChannel.Writer.TryWrite(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource, testResource2]);

        SetupConsoleLogsServices(dashboardClient);

        logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.ConsoleLogsUrl(resource: "test-resource"));

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act 1
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert 1
        logger.LogInformation("Waiting for selected resource.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "Test content", IsErrorMessage: false)]);
        consoleLogsChannel.Writer.Complete();

        logger.LogInformation("Waiting for finish message.");
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsFinishedWatchingLogs)]);

        var subscribedResourceName1 = await subscribedResourceNamesChannel.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("test-resource", subscribedResourceName1);

        navigationManager.LocationChanged += (sender, e) =>
        {
            var expectedUrl = DashboardUrls.ConsoleLogsUrl(resource: "test-resource2");
            Assert.EndsWith(expectedUrl, e.Location);

            cut.Render(builder =>
            {
                builder.Add(m => m.ResourceName, "test-resource2");
            });
        };
        consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();

        // Act 2
        logger.LogInformation("Changing resource.");
        var resourceSelect = cut.FindComponent<ResourceSelect>();
        var selectedResource = resourceSelect.Instance.Resources!.Single(resource => resource.Name == "test-resource2");
        var innerSelect = resourceSelect.FindComponent<FluentSelect<SelectViewModel<ResourceTypeDetails>, SelectViewModel<ResourceTypeDetails>>>();
        await innerSelect.InvokeAsync(() => innerSelect.Instance.ValueChanged.InvokeAsync(selectedResource));

        // Assert 2
        logger.LogInformation("Waiting for selected resource.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource2.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        var subscribedResourceName2 = await subscribedResourceNamesChannel.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("test-resource2", subscribedResourceName2);

        subscribedResourceNamesChannel.Writer.Complete();
        Assert.False(await subscribedResourceNamesChannel.Reader.WaitToReadAsync().DefaultTimeout());
    }

    [Fact]
    public void ResourceName_ChangedToMissingResource_StopsShowingPreviousLogsAndNamesDownloadAfterIt()
    {
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.ConsoleLogsUrl(resource: "test-resource"));

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });
        var instance = cut.Instance;

        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "Test content", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.GetEntries().Count == 1);

        // A link to a resource that doesn't exist, such as a replica that was replaced. The previous resource's logs
        // must not keep showing, or streaming, under the missing resource's header.
        navigationManager.NavigateTo(DashboardUrls.ConsoleLogsUrl(resource: "missing"));
        cut.Render(builder => builder.Add(p => p.ResourceName, "missing"));

        cut.WaitForState(() => instance.PageViewModel.SelectedResource is { Id: null, Name: "missing" });
        cut.WaitForState(() => instance._logEntries.GetEntries().Count == 0);
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(2, "Late content", IsErrorMessage: false)]);
        consoleLogsChannel.Writer.Complete();
        Assert.Empty(instance._logEntries.GetEntries());

        // The placeholder has no ID; downloading uses the requested name.
        Assert.StartsWith("missing-", instance.GetFileName());
    }

    [Fact]
    public async Task ModernLayout_HiddenResourceLink_StreamsLogsWithoutRevealingResource()
    {
        var viewport = CreateViewport(isDesktop: true);
        var hidden = ModelTestHelpers.CreateResource(resourceName: "hidden-instance", displayName: "hidden", state: KnownResourceState.Running, hidden: true);
        var visible = ModelTestHelpers.CreateResource(resourceName: "visible", state: KnownResourceState.Running);
        var hiddenLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var visibleLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true, initialResources: [hidden, visible],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == hidden.Name ? hiddenLogs : visibleLogs);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client, services => services.AddSingleton<ConsoleLogsManager>());
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentAnchor(this);
        var navigation = Services.GetRequiredService<NavigationManager>();
        var url = DashboardUrls.ConsoleLogsUrl("hidden");
        navigation.NavigateTo(url);
        string? resourceName = "hidden";

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Components.Pages.ConsoleLogs>(0);
            builder.AddAttribute(1, nameof(Components.Pages.ConsoleLogs.ResourceName), resourceName);
            builder.CloseComponent();
        }));
        await hiddenLogs.Writer.WriteAsync([new ResourceLogLine(1, "Hidden output", IsErrorMessage: false)]);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["Hidden output"], cut.FindComponent<LogViewer>().Instance.LogEntries!.GetEntries().Select(e => e.RawContent));
            Assert.Equal(navigation.ToAbsoluteUri(url).AbsoluteUri, navigation.Uri);
            Assert.Equal(["visible"], cut.Instance.GetPaneRows().Select(r => r.Resource.Name));
        });

        resourceName = null;
        navigation.NavigateTo(DashboardUrls.ConsoleLogsUrl());
        cut.Render();
        await visibleLogs.Writer.WriteAsync([new ResourceLogLine(1, "Visible output", IsErrorMessage: false)]);
        cut.WaitForAssertion(() =>
            Assert.Equal(["Visible output"], cut.FindComponent<LogViewer>().Instance.LogEntries!.GetEntries().Select(e => e.RawContent)));
    }

    [Fact]
    public async Task ModernLayout_ChangingSelection_KeepsLogsAndSubscriptionsForRetainedResources()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var requests = Channel.CreateUnbounded<string>();
        var stopped = Channel.CreateUnbounded<string>();
        var client = new TestDashboardClient(isEnabled: true, initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name switch
                {
                    "api" => apiLogs,
                    "worker" => workerLogs,
                    _ => throw new InvalidOperationException($"Unexpected subscription to '{name}'.")
                };
            })
        {
            OnConsoleSubscriptionDisposed = name => stopped.Writer.TryWrite(name)
        };
        var (cut, Select) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(1, "API output", IsErrorMessage: false)]);
        cut.WaitForAssertion(() => Assert.Equal(["API output"], GetLogText()));

        Select(null, ["api", "theme"]);
        Assert.Equal(["API output"], GetLogText());

        Select(null, ["api", "theme", "worker"]);
        Assert.Equal("worker", await requests.Reader.ReadAsync().DefaultTimeout());
        Assert.Equal(["API output"], GetLogText());
        await workerLogs.Writer.WriteAsync([new ResourceLogLine(1, "Worker output", IsErrorMessage: false)]);
        cut.WaitForAssertion(() => Assert.Equal(["API output", "Worker output"], GetLogText()));

        Select(null, ["api", "theme"]);
        Assert.Equal("worker", await stopped.Reader.ReadAsync().DefaultTimeout());
        Assert.Equal(["API output"], GetLogText());
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(2, "More API output", IsErrorMessage: false)]);
        cut.WaitForAssertion(() => Assert.Equal(["API output", "More API output"], GetLogText()));

        Select("theme", null);
        Assert.Equal("api", await stopped.Reader.ReadAsync().DefaultTimeout());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(Resources.ConsoleLogs.ConsoleLogsNoLogsForParameters, console.Find(".aspire-page-empty-content .aspire-empty-message").TextContent.Trim());
            Assert.Empty(console.FindComponents<LogViewer>());
        });
        Assert.False(requests.Reader.TryRead(out _));

        IEnumerable<string?> GetLogText() => console.FindComponent<LogViewer>().Instance.LogEntries!.GetEntries().Select(e => e.RawContent);
    }

    [Theory]
    [InlineData("distinct", false)]
    [InlineData("same", false)]
    [InlineData("none", false)]
    [InlineData("distinct", true)]
    public async Task ModernLayout_ChangingFullSelection_RestoresRetainedHistory(string timestamps, bool addCache)
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var cacheLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name switch { "api" => apiLogs, "worker" => workerLogs, _ => cacheLogs });
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();

        var older = CreateLine(1, 0, "API older");
        var latest = CreateLine(2, 4, "API latest");
        await apiLogs.Writer.WriteAsync([older]);
        console.WaitForAssertion(() => Assert.Equal(["API older"], GetLogText()));

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync([CreateLine(1, 2, "Worker first"), CreateLine(2, 3, "Worker second")]);
        console.WaitForAssertion(() => Assert.Equal(["API older", "Worker first", "Worker second"], GetLogText()));
        await apiLogs.Writer.WriteAsync([latest]);
        console.WaitForAssertion(() => Assert.Equal(["Worker first", "Worker second", "API latest"], GetLogText()));

        if (addCache)
        {
            Select(null, ["api", "cache"]);
        }
        else
        {
            Select("api", null);
        }
        console.WaitForAssertion(() => Assert.Equal([(1, "API older"), (2, "API latest")], GetNumberedLogs()));

        await apiLogs.Writer.WriteAsync([CreateLine(3, 5, "API live")]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API older"), (2, "API latest"), (3, "API live")], GetNumberedLogs()));

        if (addCache)
        {
            await cacheLogs.Writer.WriteAsync([CreateLine(1, 6, "Cache output")]);
            console.WaitForAssertion(() => Assert.Equal(["API latest", "API live", "Cache output"], GetLogText()));
        }
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        ResourceLogLine CreateLine(int number, int seconds, string text)
        {
            var content = timestamps == "none" ? text : $"2026-05-10T12:00:{(timestamps == "same" ? 0 : seconds):00}.000Z {text}";
            return new ResourceLogLine(number, content, IsErrorMessage: false);
        }

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Select(e => (e.LineNumber, e.Content));
        IEnumerable<string?> GetLogText() => GetNumberedLogs().Select(e => e.Item2);
    }

    [Fact]
    public async Task ModernLayout_ChangingFullSelection_RestoresEvictedPauseAndNumberingGap()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "api" ? apiLogs : workerLogs);
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var pauseManager = Services.GetRequiredService<PauseManager>();

        var older = new ResourceLogLine(1, "2026-05-10T12:00:00.000Z API older", IsErrorMessage: false);
        await apiLogs.Writer.WriteAsync([older]);
        console.WaitForAssertion(() => Assert.Equal(["API older"], GetLogText()));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        var hidden = new ResourceLogLine(2, $"{start:O} Hidden API log", IsErrorMessage: false);
        await apiLogs.Writer.WriteAsync([hidden]);
        console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null).Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync([
            new ResourceLogLine(1, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} Worker first", IsErrorMessage: false),
            new ResourceLogLine(2, $"{end.AddSeconds(2):yyyy-MM-ddTHH:mm:ss.fffK} Worker second", IsErrorMessage: false)
        ]);
        var latest = new ResourceLogLine(3, $"{end.AddSeconds(3):yyyy-MM-ddTHH:mm:ss.fffK} API latest", IsErrorMessage: false);
        await apiLogs.Writer.WriteAsync([latest]);
        console.WaitForAssertion(() => Assert.Equal(["Worker first", "Worker second", "API latest"], GetLogText()));

        Select("api", null);
        console.WaitForAssertion(() =>
        {
            Assert.Equal([(1, "API older"), (3, "API latest")], GetNumberedLogs());
            Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null).Pause!.FilteredCount);
        });
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(4, $"{end.AddSeconds(4):yyyy-MM-ddTHH:mm:ss.fffK} API live", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(3, "API latest"), (4, "API live")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
        IEnumerable<string?> GetLogText() => GetNumberedLogs().Select(e => e.Item2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernLayout_ChangingFullSelection_RestoresOutOfOrderLogs(bool timestampMiddle)
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "api" ? apiLogs : workerLogs);
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();

        await apiLogs.Writer.WriteAsync([
            new ResourceLogLine(1, "2026-05-10T12:00:02.000Z API later", IsErrorMessage: false),
            new ResourceLogLine(2, timestampMiddle ? "2026-05-10T12:00:02.500Z API middle" : "API middle", IsErrorMessage: false),
            new ResourceLogLine(3, "2026-05-10T12:00:01.000Z API earlier", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API earlier"), (2, "API later"), (3, "API middle")], GetNumberedLogs()));

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync([
            new ResourceLogLine(1, "2026-05-10T12:00:03.000Z Worker first", IsErrorMessage: false),
            new ResourceLogLine(2, "2026-05-10T12:00:04.000Z Worker second", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal(["API middle", "Worker first", "Worker second"], GetNumberedLogs().Select(e => e.Item2)));

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal([(1, "API earlier"), (2, "API later"), (3, "API middle")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_ChangingFullSelection_RetainsOnlyBoundedSourceHistory()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "api" ? apiLogs : workerLogs);
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();

        await apiLogs.Writer.WriteAsync(Enumerable.Range(1, 5).Select(i => new ResourceLogLine(i, $"API {i}", IsErrorMessage: false)).ToArray());
        console.WaitForAssertion(() => Assert.Equal([(3, "API 3"), (4, "API 4"), (5, "API 5")], GetNumberedLogs()));

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync(Enumerable.Range(1, 3).Select(i => new ResourceLogLine(i, $"Worker {i}", IsErrorMessage: false)).ToArray());
        console.WaitForAssertion(() => Assert.Equal(["Worker 1", "Worker 2", "Worker 3"], GetNumberedLogs().Select(e => e.Item2)));

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal([(3, "API 3"), (4, "API 4"), (5, "API 5")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_ChangingFullSelection_PreservesNumbersAfterOutOfOrderHistoryEviction()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var cacheLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name switch { "api" => apiLogs, "worker" => workerLogs, _ => cacheLogs });
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();

        await apiLogs.Writer.WriteAsync([
            new ResourceLogLine(1, "2026-05-10T12:00:02.000Z API second", IsErrorMessage: false),
            new ResourceLogLine(2, "2026-05-10T12:00:01.000Z API first", IsErrorMessage: false),
            new ResourceLogLine(3, "2026-05-10T12:00:03.000Z API third", IsErrorMessage: false),
            new ResourceLogLine(4, "2026-05-10T12:00:04.000Z API fourth", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal([(2, "API second"), (3, "API third"), (4, "API fourth")], GetNumberedLogs()));

        Select(null, ["api", "worker", "cache"]);
        Select(null, ["api", "worker"]);
        console.WaitForAssertion(() => Assert.Equal([(2, "API second"), (3, "API third"), (4, "API fourth")], GetNumberedLogs()));

        await workerLogs.Writer.WriteAsync([
            new ResourceLogLine(1, "2026-05-10T12:00:05.000Z Worker first", IsErrorMessage: false),
            new ResourceLogLine(2, "2026-05-10T12:00:06.000Z Worker second", IsErrorMessage: false),
            new ResourceLogLine(3, "2026-05-10T12:00:07.000Z Worker third", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal(["Worker first", "Worker second", "Worker third"], GetNumberedLogs().Select(e => e.Item2)));

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal([(2, "API second"), (3, "API third"), (4, "API fourth")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_ChangingSelection_PreservesMixedTimestampHistoryWithPause()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "api" ? apiLogs : workerLogs);
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var pauseManager = Services.GetRequiredService<PauseManager>();

        var future = DateTime.UtcNow.AddMinutes(10);
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(1, $"{future:yyyy-MM-ddTHH:mm:ss.fffK} API future", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API future")], GetNumberedLogs()));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(2, $"{start:O} Hidden output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null).Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(3, "API untimestamped", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API future"), (2, "API untimestamped")], GetNumberedLogs()));

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync([new ResourceLogLine(1, "Worker output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["API future", "API untimestamped", "Worker output"], GetNumberedLogs().Select(e => e.Item2)));

        Select("api", null);
        console.WaitForAssertion(() =>
        {
            Assert.Equal([(1, "API future"), (2, "API untimestamped")], GetNumberedLogs());
            Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null).Pause!.FilteredCount);
        });

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_ChangingMultiSelection_WithMixedSourcePauses_KeepsLineNumbersPositive()
    {
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var cacheLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var requests = Channel.CreateUnbounded<string>();
        var stopped = Channel.CreateUnbounded<string>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name switch
                {
                    "worker" => workerLogs,
                    "api" => apiLogs,
                    "cache" => cacheLogs,
                    _ => throw new InvalidOperationException($"Unexpected subscription to '{name}'.")
                };
            })
        {
            OnConsoleSubscriptionDisposed = name => stopped.Writer.TryWrite(name)
        };
        var (cut, Select) = RenderModernConsoleLogs(client, "worker");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("worker", await requests.Reader.ReadAsync().DefaultTimeout());
        Select(null, ["worker", "api", "cache"]);
        var added = new[] { await requests.Reader.ReadAsync().DefaultTimeout(), await requests.Reader.ReadAsync().DefaultTimeout() };
        Assert.Equal(["api", "cache"], added.Order());

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Equal(3, console.Instance._logEntries.GetEntries().Count(e => e.Pause is not null)));
        var pauseManager = Services.GetRequiredService<PauseManager>();
        var firstStart = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        await workerLogs.Writer.WriteAsync([new ResourceLogLine(1, $"{firstStart:O} First hidden", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause?.SourceResourceName == "worker").Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var firstEnd = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;
        await cacheLogs.Writer.WriteAsync([new ResourceLogLine(1, $"{firstStart:O} Cached hidden", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause?.SourceResourceName == "cache").Pause!.FilteredCount));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Equal(6, console.Instance._logEntries.GetEntries().Count(e => e.Pause is not null)));
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        await apiLogs.Writer.WriteAsync(Enumerable.Range(1, 3)
            .Select(i => new ResourceLogLine(i, $"{start:O} Hidden {i}", IsErrorMessage: false)).ToArray());
        console.WaitForAssertion(() => Assert.Equal(3, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause?.SourceResourceName == "api" && e.Pause.StartTime == start).Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;

        await workerLogs.Writer.WriteAsync([new ResourceLogLine(2, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} Worker after", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(2, "Worker after")], GetNumberedLogs()));

        Select(null, ["worker", "api"]);
        Assert.Equal("cache", await stopped.Reader.ReadAsync().DefaultTimeout());
        await workerLogs.Writer.WriteAsync([new ResourceLogLine(3, $"{firstEnd:O} Worker earlier", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(1, "Worker earlier"), (5, "Worker after")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_ChangingMultiSelection_PreservesNumberAfterOutOfOrderPause()
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var cacheLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name switch { "api" => apiLogs, "worker" => workerLogs, _ => cacheLogs });
        var (cut, Select) = RenderModernConsoleLogs(client, "worker");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var pauseManager = Services.GetRequiredService<PauseManager>();

        Select(null, ["worker", "api"]);
        var future = DateTime.UtcNow.AddMinutes(10);
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(1, $"{future:yyyy-MM-ddTHH:mm:ss.fffK} API future", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API future")], GetNumberedLogs()));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Equal(2, console.Instance._logEntries.GetEntries().Count(e => e.Pause is not null)));
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(2, $"{start:O} Hidden output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is { ResourcePrefix: "api" }).Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.All(console.Instance._logEntries.GetEntries().Where(e => e.Pause is not null), e => Assert.NotNull(e.Pause!.EndTime)));

        Select(null, ["worker", "api", "cache"]);
        Select(null, ["worker", "api"]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API future")], GetNumberedLogs()));

        await apiLogs.Writer.WriteAsync([new ResourceLogLine(3, $"{start.AddSeconds(-1):yyyy-MM-ddTHH:mm:ss.fffK} API earlier", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal([(1, "API earlier"), (2, "API future")], GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_AddingReplica_UpdatesRetainedLogPrefixes()
    {
        var firstLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var secondLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resources = new ConcurrentQueue<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var requests = Channel.CreateUnbounded<string>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api-one", displayName: "api")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resources.Enqueue(channel);
                return channel;
            },
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name == "api-one" ? firstLogs : secondLogs;
            });
        var (cut, Select) = RenderModernConsoleLogs(client, "api-one");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api-one", await requests.Reader.ReadAsync().DefaultTimeout());

        await firstLogs.Writer.WriteAsync([new ResourceLogLine(1, "First output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["First output"], GetLogText()));

        cut.WaitForState(() => resources.Count >= 2);
        foreach (var channel in resources)
        {
            await channel.Writer.WriteAsync([
                new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("api-two", displayName: "api"))
            ]);
        }
        cut.WaitForElement("[data-resource-name='api-two']");
        Select(null, ["api-one", "api-two"]);
        Assert.Equal("api-two", await requests.Reader.ReadAsync().DefaultTimeout());

        await firstLogs.Writer.WriteAsync([new ResourceLogLine(2, "More first output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["First output", "More first output"], GetLogText()));
        await secondLogs.Writer.WriteAsync([new ResourceLogLine(1, "Second output", IsErrorMessage: false)]);
        console.WaitForAssertion(() =>
        {
            Assert.Equal(["First output", "More first output", "Second output"], GetLogText());
            Assert.Equal(["api-one", "api-one", "api-two"], console.FindAll(".resource-prefix").Select(e => e.TextContent));
        });

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.Content);
    }

    [Fact]
    public async Task ModernLayout_DeletedReplicas_ReleaseSubscriptionsButKeepDisplayedLogs()
    {
        var resources = new ConcurrentQueue<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var logs = new ConcurrentDictionary<string, Channel<IReadOnlyList<ResourceLogLine>>>();
        var requests = Channel.CreateUnbounded<string>();
        var stopped = Channel.CreateUnbounded<string>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resources.Enqueue(channel);
                return channel;
            },
            consoleLogsChannelProvider: name =>
            {
                var channel = logs.GetOrAdd(name, _ => Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>());
                requests.Writer.TryWrite(name);
                return channel;
            })
        {
            OnConsoleSubscriptionDisposed = name => stopped.Writer.TryWrite(name)
        };
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 4 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        Select(null, null);
        cut.WaitForState(() => resources.Count >= 2);

        await logs["api"].Writer.WriteAsync([new ResourceLogLine(1, "API", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["API"], GetLogText()));
        var expected = new List<string> { "API" };
        for (var i = 1; i <= 3; i++)
        {
            var replica = ModelTestHelpers.CreateResource($"replica-{i}");
            foreach (var channel in resources)
            {
                await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, replica)]);
            }
            Assert.Equal(replica.Name, await requests.Reader.ReadAsync().DefaultTimeout());
            await logs[replica.Name].Writer.WriteAsync([new ResourceLogLine(1, replica.Name, IsErrorMessage: false)]);
            expected.Add(replica.Name);
            console.WaitForAssertion(() => Assert.Equal(expected, GetLogText()));

            foreach (var channel in resources)
            {
                await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Delete, replica)]);
            }
            Assert.Equal(replica.Name, await stopped.Reader.ReadAsync().DefaultTimeout());
            console.WaitForAssertion(() =>
            {
                Assert.Equal(1, console.Instance.ConsoleLogSubscriptionCount);
                Assert.Equal(expected, GetLogText());
            });
        }

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal(["API"], GetLogText()));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.Content);
    }

    [Fact]
    public async Task ModernLayout_RecreatedSingleResource_ResubscribesToLogs()
    {
        var initialLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var replacementLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resources = new ConcurrentQueue<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var requests = Channel.CreateUnbounded<string>();
        var stopped = Channel.CreateUnbounded<string>();
        var attempts = 0;
        var api = ModelTestHelpers.CreateResource("api");
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [api],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resources.Enqueue(channel);
                return channel;
            },
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return Interlocked.Increment(ref attempts) == 1 ? initialLogs : replacementLogs;
            })
        {
            OnConsoleSubscriptionDisposed = name => stopped.Writer.TryWrite(name)
        };
        var (cut, _) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        await initialLogs.Writer.WriteAsync([new ResourceLogLine(1, "Original output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["Original output"], GetLogText()));

        cut.WaitForState(() => resources.Count >= 2);
        foreach (var channel in resources)
        {
            await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Delete, api)]);
        }
        Assert.Equal("api", await stopped.Reader.ReadAsync().DefaultTimeout());
        foreach (var channel in resources)
        {
            await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, api)]);
        }
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        await replacementLogs.Writer.WriteAsync([new ResourceLogLine(1, "Replacement output", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["Replacement output"], GetLogText()));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernLayout_RecreatedResource_RestoresItsPauseWithoutStaleFilters(bool deleteDuringPause)
    {
        var initialApiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var replacementApiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var cacheLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resources = new ConcurrentQueue<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var requests = Channel.CreateUnbounded<string>();
        var stopped = Channel.CreateUnbounded<string>();
        var apiAttempts = 0;
        var api = ModelTestHelpers.CreateResource("api");
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [api, ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resources.Enqueue(channel);
                return channel;
            },
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name switch
                {
                    "api" => Interlocked.Increment(ref apiAttempts) == 1 ? initialApiLogs : replacementApiLogs,
                    "worker" => workerLogs,
                    _ => cacheLogs
                };
            })
        {
            OnConsoleSubscriptionDisposed = name => stopped.Writer.TryWrite(name)
        };
        var (cut, Select) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        Select(null, ["api", "worker", "cache"]);
        Assert.Equal(["cache", "worker"], new[] { await requests.Reader.ReadAsync().DefaultTimeout(), await requests.Reader.ReadAsync().DefaultTimeout() }.Order());

        var first = new ResourceLogLine(1, $"{DateTime.UtcNow.AddSeconds(-1):yyyy-MM-ddTHH:mm:ss.fffK} API before", IsErrorMessage: false);
        await initialApiLogs.Writer.WriteAsync([first]);
        console.WaitForAssertion(() => Assert.Equal(["API before"], GetLogText()));

        var pauseManager = Services.GetRequiredService<PauseManager>();
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        var hidden = new ResourceLogLine(2, $"{start:O} API hidden", IsErrorMessage: false);
        await initialApiLogs.Writer.WriteAsync([hidden]);
        console.WaitForAssertion(() => Assert.Equal(1, GetApiPause().FilteredCount));
        if (!deleteDuringPause)
        {
            cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        }

        cut.WaitForState(() => resources.Count >= 2);
        foreach (var channel in resources)
        {
            await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Delete, api)]);
        }
        Assert.Equal("api", await stopped.Reader.ReadAsync().DefaultTimeout());
        Assert.Equal(["API before"], GetLogText());
        if (deleteDuringPause)
        {
            Assert.Null(GetApiPause().EndTime);
            cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
            console.WaitForAssertion(() => Assert.NotNull(GetApiPause().EndTime));
        }
        var end = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;
        foreach (var channel in resources)
        {
            await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, api)]);
        }
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());

        await replacementApiLogs.Writer.WriteAsync([
            first, hidden,
            new ResourceLogLine(3, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} API after", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() =>
        {
            Assert.Equal(["API before", "API after"], GetLogText());
            Assert.Equal(1, GetApiPause().FilteredCount);
        });

        LogPauseViewModel GetApiPause() => Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is { ResourcePrefix: "api" }).Pause!;
        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => e.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernLayout_PauseAfterReplicaAdded_HidesLogsAndPreservesLineNumberWhenNarrowed(bool narrowBeforeResumedOutput)
    {
        var apiLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var otherLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resources = new ConcurrentQueue<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var requests = Channel.CreateUnbounded<string>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api-one", displayName: "api")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                resources.Enqueue(channel);
                return channel;
            },
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name == "api-one" ? apiLogs : otherLogs;
            });
        var (cut, Select) = RenderModernConsoleLogs(client, "api-one");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api-one", await requests.Reader.ReadAsync().DefaultTimeout());

        cut.WaitForState(() => resources.Count >= 2);
        foreach (var resourceChannel in resources)
        {
            await resourceChannel.Writer.WriteAsync([
                new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("api-two", displayName: "api"))
            ]);
        }
        cut.WaitForElement("[data-resource-name='api-two']");
        Select(null, ["api-one", "api-two"]);
        Assert.Equal("api-two", await requests.Reader.ReadAsync().DefaultTimeout());

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Contains(GetEntries(), e => e.ResourcePrefix == "api-one" && e.Pause is not null));
        var start = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].Start;
        var duringPause = $"{start:O} Hidden API output";
        await apiLogs.Writer.WriteAsync([
            new ResourceLogLine(1, duringPause, IsErrorMessage: false),
            new ResourceLogLine(2, duringPause, IsErrorMessage: false),
            new ResourceLogLine(3, duringPause, IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal(3, Assert.Single(GetEntries(), e => e.ResourcePrefix == "api-one").Pause!.FilteredCount));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].End!.Value;
        if (narrowBeforeResumedOutput)
        {
            Select("api-one", null);
        }
        await apiLogs.Writer.WriteAsync([new ResourceLogLine(4, $"{end.AddMilliseconds(1):yyyy-MM-ddTHH:mm:ss.fffK} API resumed", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Single(GetEntries(), e => e.Content == "API resumed"));

        if (!narrowBeforeResumedOutput)
        {
            Select("api-one", null);
        }
        console.WaitForAssertion(() => Assert.Collection(GetEntries(),
            e => Assert.Equal(3, e.Pause!.FilteredCount),
            e =>
            {
                Assert.Equal("API resumed", e.Content);
                Assert.Equal(4, e.LineNumber);
            }));

        IList<LogEntry> GetEntries() => console.Instance._logEntries.GetEntries();
    }

    [Fact]
    public async Task ModernLayout_FailedStream_RetriesAndDoesNotDuplicateReplayedLogs()
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "theme" ? themeLogs : Interlocked.Increment(ref attempts) == 1 ? initial : retry);
        var (cut, Select) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var first = new ResourceLogLine(1, "2026-05-10T12:00:00.000Z Repeated", IsErrorMessage: false);
        var second = new ResourceLogLine(2, first.Content, IsErrorMessage: false);

        await initial.Writer.WriteAsync([first]);
        console.WaitForAssertion(() => Assert.Equal(["Repeated"], GetLogText()));
        // The last batch can still be queued in the viewer when the stream failure arrives.
        await initial.Writer.WriteAsync([second]);
        initial.Writer.Complete(new IOException("Disconnected"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var start = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].Start;
        console.WaitForAssertion(() => Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null));

        Select(null, ["api", "theme"]);
        await retry.Writer.WriteAsync([
            first, second,
            new ResourceLogLine(3, "2026-05-10T12:00:01.000Z New output", IsErrorMessage: false),
            new ResourceLogLine(4, $"{start:O} Paused output", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() =>
        {
            Assert.Equal(["Repeated", "Repeated", "New output"], GetLogText());
            Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is { ResourcePrefix: "api" }).Pause!.FilteredCount);
        });
        Assert.Equal(2, Volatile.Read(ref attempts));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => e.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernLayout_FailedStream_ShortenedBacklogReplacesOnlyAfterReplayArrives(bool hasAnsiState)
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var secondRetry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "theme" ? themeLogs : Interlocked.Increment(ref attempts) switch { 1 => initial, 2 => retry, _ => secondRetry });
        var (cut, Select) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        // The shortened replay starts at "Later", without the color state established by the first line.
        var first = new ResourceLogLine(1, hasAnsiState ? "\u001b[31mRepeated" : "Repeated", IsErrorMessage: false);
        var second = new ResourceLogLine(2, "Later", IsErrorMessage: false);
        await initial.Writer.WriteAsync([first, second]);
        console.WaitForAssertion(() => Assert.Equal(["Repeated", "Later"], GetLogText()));
        initial.Writer.Complete(new IOException("Disconnected"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        Select(null, ["api", "theme"]);
        console.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref attempts)));
        Assert.Equal(["Repeated", "Later"], GetLogText());
        await retry.Writer.WriteAsync([second with { LineNumber = 1 }]);
        await retry.Writer.WriteAsync([first with { LineNumber = 2 }]);
        console.WaitForAssertion(() => Assert.Equal(["Later", "Repeated"], GetLogText()));

        Select("api", null);
        retry.Writer.Complete(new IOException("Disconnected again"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        Select(null, ["api", "theme"]);
        await secondRetry.Writer.WriteAsync([
            second with { LineNumber = 1 },
            first with { LineNumber = 2 },
            new ResourceLogLine(3, "After second retry", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal(["Later", "Repeated", "After second retry"], GetLogText()));
        Assert.Equal(3, Volatile.Read(ref attempts));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.GetStrippedLogContent());
    }

    [Fact]
    public async Task ModernLayout_FailedStream_RetryReplacesOnlyFailedSourceHistory()
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestSink();
        sink.MessageLogged += entry =>
        {
            if (entry.Message?.Contains("finished watching logs for resource api", StringComparison.Ordinal) == true)
            {
                finished.TrySetResult();
            }
        };
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("theme")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name switch
            {
                "api" => Interlocked.Increment(ref attempts) == 1 ? initial : retry,
                "worker" => workerLogs,
                _ => themeLogs
            });
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 6 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services =>
        {
            services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options));
            services.AddSingleton<ILogger<Components.Pages.ConsoleLogs>>(
                new TestLogger<Components.Pages.ConsoleLogs>(new TestLoggerFactory(sink, enabled: true)));
        });
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var first = new ResourceLogLine(1, "API first", IsErrorMessage: false);
        var second = new ResourceLogLine(2, "API second", IsErrorMessage: false);
        await initial.Writer.WriteAsync([first, second]);
        console.WaitForAssertion(() => Assert.Equal(["API first", "API second"], GetLogText()));

        Select(null, ["api", "worker"]);
        await workerLogs.Writer.WriteAsync([
            new ResourceLogLine(1, "Worker first", IsErrorMessage: false),
            new ResourceLogLine(2, "Worker second", IsErrorMessage: false),
            new ResourceLogLine(3, "Worker third", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() => Assert.Equal(["API first", "API second", "Worker first", "Worker second", "Worker third"], GetLogText()));

        initial.Writer.Complete(new IOException("Disconnected"));
        await finished.Task.DefaultTimeout();
        Select(null, ["api", "worker", "theme"]);
        console.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref attempts)));
        Assert.Equal(["API first", "API second", "Worker first", "Worker second", "Worker third"], GetLogText());
        await retry.Writer.WriteAsync([first, second, new ResourceLogLine(3, "API new", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["Worker first", "Worker second", "Worker third", "API first", "API second", "API new"], GetLogText()));

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal(["API first", "API second", "API new"], GetLogText()));
        Assert.Equal(2, Volatile.Read(ref attempts));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.Content);
    }

    [Fact]
    public async Task ModernLayout_FailedStream_RetryDoesNotRestoreEvictedSourceRows()
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("theme")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "theme" ? themeLogs : Interlocked.Increment(ref attempts) == 1 ? initial : retry);
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var lines = Enumerable.Range(1, 5).Select(i => new ResourceLogLine(i, $"API {i}", IsErrorMessage: false)).ToArray();

        await initial.Writer.WriteAsync(lines);
        console.WaitForAssertion(() => Assert.Equal(["API 3", "API 4", "API 5"], GetLogText()));
        initial.Writer.Complete(new IOException("Disconnected"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        Select(null, ["api", "theme"]);
        await retry.Writer.WriteAsync(lines);
        console.WaitForAssertion(() => Assert.Equal(["API 3", "API 4", "API 5"], GetLogText()));
        await retry.Writer.WriteAsync([new ResourceLogLine(6, "API 6", IsErrorMessage: false)]);
        console.WaitForAssertion(() => Assert.Equal(["API 4", "API 5", "API 6"], GetLogText()));

        IEnumerable<string?> GetLogText() => console.Instance._logEntries.GetEntries().Select(e => e.Content);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task ModernLayout_FailedStream_RetryAfterPauseEviction_PreservesLineNumbers(bool includeWorker, int hiddenCount)
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("theme"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name switch
            {
                "theme" => themeLogs,
                "worker" => workerLogs,
                _ => Interlocked.Increment(ref attempts) == 1 ? initial : retry
            });
        var options = new DashboardOptions { Frontend = { MaxConsoleLogCount = 3 } };
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options)));
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var before = new ResourceLogLine(1, $"{DateTime.UtcNow.AddMinutes(-1):yyyy-MM-ddTHH:mm:ss.fffK} Before", IsErrorMessage: false);
        await initial.Writer.WriteAsync([before]);
        console.WaitForAssertion(() => Assert.Equal([(1, "Before")], GetNumberedLogs()));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var pauseManager = Services.GetRequiredService<PauseManager>();
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        var hidden = Enumerable.Range(2, hiddenCount)
            .Select(i => new ResourceLogLine(i, $"{start:O} Hidden {i}", IsErrorMessage: false)).ToArray();
        await initial.Writer.WriteAsync(hidden);
        console.WaitForAssertion(() => Assert.Equal(hiddenCount, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause is not null).Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;
        var after = Enumerable.Range(hiddenCount + 2, 4)
            .Select(i => new ResourceLogLine(i, $"{end.AddSeconds(i):yyyy-MM-ddTHH:mm:ss.fffK} Output {i}", IsErrorMessage: false)).ToArray();
        await initial.Writer.WriteAsync(after[..3]);
        console.WaitForAssertion(() =>
        {
            Assert.Equal(after.Take(3).Select(e => (e.LineNumber, (string?)$"Output {e.LineNumber}")), GetNumberedLogs());
            Assert.All(console.Instance._logEntries.GetEntries(), e => Assert.Null(e.Pause));
        });

        initial.Writer.Complete(new IOException("Disconnected"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);
        Select(null, includeWorker ? ["api", "theme", "worker"] : ["api", "theme"]);
        console.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref attempts)));
        if (includeWorker)
        {
            await workerLogs.Writer.WriteAsync([new ResourceLogLine(1, $"{end.AddSeconds(20):yyyy-MM-ddTHH:mm:ss.fffK} Worker", IsErrorMessage: false)]);
            console.WaitForAssertion(() => Assert.Equal([$"Output {after[1].LineNumber}", $"Output {after[2].LineNumber}", "Worker"], GetNumberedLogs().Select(e => e.Item2)));
        }
        await retry.Writer.WriteAsync([before, .. hidden, .. after]);
        if (includeWorker)
        {
            console.WaitForAssertion(() =>
            {
                var logs = GetNumberedLogs().ToArray();
                Assert.Equal([$"Output {after[2].LineNumber}", $"Output {after[3].LineNumber}", "Worker"], logs.Select(e => e.Item2));
                Assert.Equal(logs[0].Item1 + 1, logs[1].Item1);
                Assert.Equal(logs[1].Item1 + 1, logs[2].Item1);
            });
        }
        else
        {
            console.WaitForAssertion(() => Assert.Equal(after.Skip(1).Select(e => (e.LineNumber, (string?)$"Output {e.LineNumber}")), GetNumberedLogs()));
        }

        Select("api", null);
        console.WaitForAssertion(() => Assert.Equal(after.Skip(1).Select(e => (e.LineNumber, (string?)$"Output {e.LineNumber}")), GetNumberedLogs()));

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("filtered")]
    [InlineData("out-of-order")]
    public async Task ModernLayout_FailedStream_RetryWithOnlyPauseMarkers_PreservesLineNumber(string scenario)
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var workerLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var requests = Channel.CreateUnbounded<string>();
        var attempts = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestSink();
        sink.MessageLogged += entry =>
        {
            if (entry.Message?.Contains("finished watching logs for resource api", StringComparison.Ordinal) == true)
            {
                finished.TrySetResult();
            }
        };
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker"), ModelTestHelpers.CreateResource("theme")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name =>
            {
                requests.Writer.TryWrite(name);
                return name switch
                {
                    "api" => Interlocked.Increment(ref attempts) == 1 ? initial : retry,
                    "worker" => workerLogs,
                    _ => themeLogs
                };
            });
        var (cut, Select) = RenderModernConsoleLogs(client, "api", services =>
        {
            services.AddSingleton<ILogger<Components.Pages.ConsoleLogs>>(
                new TestLogger<Components.Pages.ConsoleLogs>(new TestLoggerFactory(sink, enabled: true)));
        });
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        Assert.Equal("api", await requests.Reader.ReadAsync().DefaultTimeout());
        var beforeTime = DateTime.UtcNow.AddMinutes(-1);
        var before = new ResourceLogLine(1, $"{beforeTime:yyyy-MM-ddTHH:mm:ss.fffK} Before", IsErrorMessage: false);
        await initial.Writer.WriteAsync([before]);
        console.WaitForAssertion(() => Assert.Equal([(1, "Before")], GetNumberedLogs()));

        Select(null, ["api", "theme"]);
        Assert.Equal("theme", await requests.Reader.ReadAsync().DefaultTimeout());
        Select(null, ["api", "theme", "worker"]);
        Assert.Equal("worker", await requests.Reader.ReadAsync().DefaultTimeout());
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Equal(3, console.Instance._logEntries.GetEntries().Count(e => e.Pause is not null)));
        var pauseManager = Services.GetRequiredService<PauseManager>();
        var start = pauseManager.ConsoleLogPauseIntervals[^1].Start;
        await workerLogs.Writer.WriteAsync(Enumerable.Range(1, 3)
            .Select(i => new ResourceLogLine(i, $"{start:O} Hidden {i}", IsErrorMessage: false)).ToArray());
        console.WaitForAssertion(() => Assert.Equal(3, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause?.SourceResourceName == "worker").Pause!.FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = pauseManager.ConsoleLogPauseIntervals[^1].End!.Value;

        initial.Writer.Complete(new IOException("Disconnected"));
        await finished.Task.DefaultTimeout();
        Select(null, ["api", "worker"]);
        console.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref attempts)));
        if (scenario == "filtered")
        {
            await retry.Writer.WriteAsync([new ResourceLogLine(1, $"{start:O} Hidden API", IsErrorMessage: false)]);
            console.WaitForAssertion(() => Assert.Equal(1, Assert.Single(console.Instance._logEntries.GetEntries(), e => e.Pause?.SourceResourceName == "api").Pause!.FilteredCount));
        }
        var replay = scenario switch
        {
            "before" => new ResourceLogLine(1, $"{beforeTime:yyyy-MM-ddTHH:mm:ss.fffK} Replayed", IsErrorMessage: false),
            "after" => new ResourceLogLine(4, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} After", IsErrorMessage: false),
            "filtered" => new ResourceLogLine(2, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} After", IsErrorMessage: false),
            "out-of-order" => new ResourceLogLine(1, $"{end.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffK} After", IsErrorMessage: false),
            _ => throw new InvalidOperationException($"Unexpected scenario: {scenario}.")
        };
        await retry.Writer.WriteAsync([replay]);
        console.WaitForAssertion(() => Assert.Equal(
            scenario == "before" ? [(1, "Replayed")] : [(4, "After")],
            GetNumberedLogs()));
        if (scenario == "out-of-order")
        {
            await retry.Writer.WriteAsync([new ResourceLogLine(2, $"{beforeTime:yyyy-MM-ddTHH:mm:ss.fffK} Replayed", IsErrorMessage: false)]);
            console.WaitForAssertion(() => Assert.Equal([(4, "Replayed"), (5, "After")], GetNumberedLogs()));
        }

        IEnumerable<(int, string?)> GetNumberedLogs() => console.Instance._logEntries.GetEntries().Where(e => e.Pause is null).Select(e => (e.LineNumber, e.Content));
    }

    [Fact]
    public async Task ModernLayout_FailedStream_RetryRecountsRetainedPause()
    {
        var initial = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var retry = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var themeLogs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var attempts = 0;
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("theme")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name => name == "theme" ? themeLogs : Interlocked.Increment(ref attempts) == 1 ? initial : retry);
        var (cut, Select) = RenderModernConsoleLogs(client, "api");
        var console = cut.FindComponent<Components.Pages.ConsoleLogs>();
        var before = new ResourceLogLine(1, $"{DateTime.UtcNow.AddMinutes(-1):yyyy-MM-ddTHH:mm:ss.fffK} Before", IsErrorMessage: false);
        await initial.Writer.WriteAsync([before]);
        console.WaitForAssertion(() => Assert.Equal(["Before"], GetLogText()));

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var start = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].Start;
        var hidden = new ResourceLogLine(2, $"{start:O} Hidden", IsErrorMessage: false);
        await initial.Writer.WriteAsync([hidden]);
        console.WaitForAssertion(() => Assert.Equal(1, GetPause().FilteredCount));
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var end = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].End!.Value;
        var after = new ResourceLogLine(3, $"{end.AddMilliseconds(1):yyyy-MM-ddTHH:mm:ss.fffK} After", IsErrorMessage: false);
        await initial.Writer.WriteAsync([after]);
        console.WaitForAssertion(() => Assert.Equal(["Before", "After"], GetLogText()));
        initial.Writer.Complete(new IOException("Disconnected"));
        console.WaitForState(() => console.Instance.PageViewModel.Status == Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        Select(null, ["api", "theme"]);
        console.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref attempts)));
        Assert.Equal(["Before", "After"], GetLogText());
        Assert.Equal(1, GetPause().FilteredCount);

        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        console.WaitForAssertion(() => Assert.Equal(2, GetApiEntries().Count(e => e.Pause is not null)));
        var retryPauseStart = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].Start;
        cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button").Click();
        var retryPauseEnd = Services.GetRequiredService<PauseManager>().ConsoleLogPauseIntervals[^1].End!.Value;
        console.WaitForAssertion(() => Assert.All(GetApiEntries().Where(e => e.Pause is not null), e => Assert.NotNull(e.Pause!.EndTime)));

        await retry.Writer.WriteAsync([
            before, hidden, after,
            new ResourceLogLine(4, $"{retryPauseStart:O} Hidden during retry", IsErrorMessage: false),
            new ResourceLogLine(5, $"{retryPauseEnd.AddMilliseconds(1):yyyy-MM-ddTHH:mm:ss.fffK} New", IsErrorMessage: false)
        ]);
        console.WaitForAssertion(() =>
        {
            Assert.Equal(["Before", "After", "New"], GetLogText());
            Assert.Equal([1, 1], GetApiEntries().Where(e => e.Pause is not null).Select(e => e.Pause!.FilteredCount));
        });

        IEnumerable<LogEntry> GetApiEntries() => console.Instance._logEntries.GetEntries().Where(e => e.SourceResourceName == "api");
        IEnumerable<string?> GetLogText() => GetApiEntries().Where(e => e.Pause is null).Select(e => e.Content);
        LogPauseViewModel GetPause() => Assert.Single(GetApiEntries(), e => e.Pause is not null).Pause!;
    }

    private (IRenderedComponent<ResourcesLayout> Layout, Action<string?, string[]?> Select) RenderModernConsoleLogs(
        TestDashboardClient client, string initialResource, Action<IServiceCollection>? configureServices = null)
    {
        var viewport = CreateViewport(isDesktop: true);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client, services =>
        {
            services.AddSingleton<ConsoleLogsManager>();
            configureServices?.Invoke(services);
        });
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentAnchor(this);
        var navigation = Services.GetRequiredService<NavigationManager>();
        string? resourceName = initialResource;
        string[]? selection = null;
        navigation.NavigateTo(DashboardUrls.ConsoleLogsUrl(resourceName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Components.Pages.ConsoleLogs>(0);
            body.AddComponentParameter(1, nameof(Components.Pages.ConsoleLogs.ResourceName), resourceName);
            body.AddComponentParameter(2, nameof(Components.Pages.ConsoleLogs.SelectedResourceNames), selection);
            body.CloseComponent();
        }));
        return (cut, (name, selected) =>
        {
            resourceName = name;
            selection = selected;
            var url = DashboardUrls.ConsoleLogsUrl(name);
            navigation.NavigateTo(selected is not null ? DashboardUrls.AddResourceSelection(url, selected) : url);
            cut.Render();
        });
    }

    [Fact]
    public async Task ToggleHiddenResources_HiddenResourceVisibilityAndSelection_WorksCorrectly()
    {
        // Arrange
        var regularResource1 = ModelTestHelpers.CreateResource(resourceName: "regular-resource1", state: KnownResourceState.Running);
        var regularResource2 = ModelTestHelpers.CreateResource(resourceName: "regular-resource2", state: KnownResourceState.Running);
        var hiddenResource = ModelTestHelpers.CreateResource(resourceName: "hidden-resource", state: KnownResourceState.Running, hidden: true);

        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [regularResource1, regularResource2, hiddenResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act & Assert 1: Render component - initially hidden resource should not be visible
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;

        // Wait for resources to load - use resource select component as proxy
        cut.WaitForAssertion(() =>
        {
            var resourceSelect = cut.FindComponent<ResourceSelect>();
            // Should have "All" + 2 regular resources when resources are loaded
            Assert.Equal(3, resourceSelect.Instance.Resources!.Count());
        });

        // Initially, hidden resources should not be shown
        var resourceSelect = cut.FindComponent<ResourceSelect>();
        // Should have "All" + 2 regular resources (hidden resource filtered out)
        Assert.Collection(
            resourceSelect.Instance.Resources!,
            resource => Assert.Equal(Resources.ControlsStrings.LabelAll, resource.Name),
            resource => Assert.Equal("regular-resource1", resource.Name),
            resource => Assert.Equal("regular-resource2", resource.Name));

        // Act & Assert 2: Click the settings menu button to show the menu, then click "Show hidden resources"
        var settingsMenuButton = cut.Find("fluent-button[data-tooltip='" + Resources.ConsoleLogs.ConsoleLogsSettings + "']");
        Assert.NotNull(settingsMenuButton);
        settingsMenuButton.Click();

        // Find and click the "Show hidden resources" menu item
        var settingsMenu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Items.Any(i => i.Text == Resources.ControlsStrings.ShowHiddenResources));
        var showHiddenMenuItem = settingsMenu.Instance.Items.Single(i => i.Text == Resources.ControlsStrings.ShowHiddenResources);
        Assert.NotNull(showHiddenMenuItem.OnClick);
        await cut.InvokeAsync(() => settingsMenu.Instance.OpenChanged.InvokeAsync(false));
        await cut.InvokeAsync(showHiddenMenuItem.OnClick);
        cut.Render();

        // Wait for UI to update
        cut.WaitForAssertion(() =>
        {
            // Should now have "All" + all three resources
            Assert.Equal(
                new[] { Resources.ControlsStrings.LabelAll, "regular-resource1", "regular-resource2", "hidden-resource" }.Order(),
                cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(resource => resource.Name).Order());
        });

        // Act & Assert 3: Click "Hide hidden resources" to hide them again
        // Note: We stay on "All" view to test the hide functionality
        cut.WaitForAssertion(() => Assert.False(settingsMenu.Instance.Open));
        settingsMenuButton.Click();
        settingsMenu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Items.Any(i => i.Text == Resources.ControlsStrings.HideHiddenResources));
        var hideHiddenMenuItem = settingsMenu.Instance.Items.Single(i => i.Text == Resources.ControlsStrings.HideHiddenResources);
        Assert.NotNull(hideHiddenMenuItem.OnClick);
        await cut.InvokeAsync(() => settingsMenu.Instance.OpenChanged.InvokeAsync(false));
        await cut.InvokeAsync(hideHiddenMenuItem.OnClick);
        cut.Render();

        // Wait for UI to update - hidden resource should be filtered out
        cut.WaitForAssertion(() =>
        {
            // Should be back to "All" + 2 regular resources only
            Assert.Equal(
                new[] { Resources.ControlsStrings.LabelAll, "regular-resource1", "regular-resource2" }.Order(),
                cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(resource => resource.Name).Order());
        });
    }

    [Fact]
    public async Task ResourcesLayout_AllResources_HiddenConsoleLogsFollowTheVisibilityToggle()
    {
        var viewport = CreateViewport(isDesktop: true);
        var client = new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker", hidden: true)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: name =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
                channel.Writer.TryWrite([new ResourceLogLine(1, $"{name} log", IsErrorMessage: false)]);
                return channel;
            });
        SetupConsoleLogsServices(client);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Components.Pages.ConsoleLogs>(0);
            body.CloseComponent();
        }));
        var page = cut.WaitForComponent<Components.Pages.ConsoleLogs>();

        page.WaitForAssertion(() => Assert.Equal(["api log"], GetLogs()));
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: true);
        page.WaitForAssertion(() => Assert.Equal(["api log", "worker log"], GetLogs()));

        var settingsMenu = cut.FindComponents<AspireMenuButton>()
            .Single(menu => menu.Instance.Title == Resources.ConsoleLogs.ConsoleLogsSettings);
        var hideItem = Assert.Single(settingsMenu.Instance.ItemsProvider(),
            item => item.Text == Resources.ControlsStrings.HideHiddenResources);
        await page.InvokeAsync(hideItem.OnClick!);
        page.WaitForAssertion(() => Assert.Equal(["api log"], GetLogs()));
        Assert.False(cut.Instance.ShowHiddenResources);

        IEnumerable<string?> GetLogs() => page.Instance._logEntries.GetEntries().Select(entry => entry.RawContent).Order();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourcesLayout_ExplicitHiddenResource_CanClearAndContinueStreamingLogs(bool initiallyShowHiddenResources)
    {
        var viewport = CreateViewport(isDesktop: true);
        var worker = ModelTestHelpers.CreateResource("worker", hidden: true);
        var logs = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), worker],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            consoleLogsChannelProvider: _ => logs);
        SetupConsoleLogsServices(client);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        var sessionStorage = Assert.IsType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        sessionStorage.OnGetAsync = key => key == BrowserStorageKeys.ResourcesShowHiddenResources
            ? (true, initiallyShowHiddenResources)
            : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl(worker.Name));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport).Add(p => p.Body, body =>
        {
            body.OpenComponent<Components.Pages.ConsoleLogs>(0);
            body.AddComponentParameter(1, nameof(Components.Pages.ConsoleLogs.ResourceName), worker.Name);
            body.CloseComponent();
        }));
        var page = cut.WaitForComponent<Components.Pages.ConsoleLogs>();

        await logs.Writer.WriteAsync([new ResourceLogLine(1, "before clear", IsErrorMessage: false)]);
        page.WaitForAssertion(() => Assert.Collection(page.Instance._logEntries.GetEntries(),
            entry => Assert.Equal("before clear", entry.RawContent)));

        Assert.Equal(initiallyShowHiddenResources, cut.Instance.ShowHiddenResources);
        if (initiallyShowHiddenResources)
        {
            await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: false);
        }

        Assert.False(cut.Instance.ShowHiddenResources);
        Assert.Equal(worker.Name, page.Instance.PageViewModel.SelectedResource.Id?.InstanceId);
        var clearButton = cut.FindComponent<ClearSignalsButton>().FindComponent<AspireMenuButton>();
        var clearItem = Assert.Single(clearButton.Instance.ItemsProvider(), item => item.Id == "clear-menu-resource");
        Assert.False(clearItem.IsDisabled);
        await page.InvokeAsync(clearItem.OnClick!);

        Assert.Equal([worker.Name], Assert.Single(client.ClearedConsoleLogs).ResourceNames);
        await logs.Writer.WriteAsync([new ResourceLogLine(2, "after clear", IsErrorMessage: false)]);
        page.WaitForAssertion(() => Assert.Collection(page.Instance._logEntries.GetEntries(),
            entry => Assert.Equal("after clear", entry.RawContent)));
    }

    [Fact]
    public void ToggleHiddenResourcesMenuItem_WhenSingleResourceSelected_NotShown()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var hiddenResource = ModelTestHelpers.CreateResource(resourceName: "hidden-resource", state: KnownResourceState.Running, hidden: true);

        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource, hiddenResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act: Render component with a specific resource selected
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ViewportInformation, viewport);
            builder.Add(p => p.ResourceName, "test-resource");
        });

        var instance = cut.Instance;

        // Wait for resources to load and specific resource to be selected
        cut.WaitForState(() => instance.PageViewModel.SelectedResource?.Id?.InstanceId == "test-resource");

        // Act: Click the settings menu button
        var settingsMenuButton = cut.Find("fluent-button[data-tooltip='" + Resources.ConsoleLogs.ConsoleLogsSettings + "']");
        Assert.NotNull(settingsMenuButton);
        settingsMenuButton.Click();

        // Assert: The "Show hidden resources" / "Hide hidden resources" menu item should NOT be present
        cut.WaitForAssertion(() =>
        {
            var menuItems = cut.FindAll("fluent-menu-item");
            var hiddenResourcesMenuItems = menuItems.Where(item =>
            {
                var text = item.TextContent;
                return text.Contains(Resources.ControlsStrings.ShowHiddenResources) ||
                       text.Contains(Resources.ControlsStrings.HideHiddenResources);
            }).ToList();

            Assert.Empty(hiddenResourcesMenuItems);
        });
    }

    [Fact]
    public async Task ResourceName_ViaUrlAndResourceLoaded_LogViewerUpdated()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var subscribedResourceNameTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                subscribedResourceNameTcs.TrySetResult(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert
        logger.LogInformation("Resource and subscription should be set immediately on first render.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        var subscribedResource = await subscribedResourceNameTcs.Task;
        Assert.Equal("test-resource", subscribedResource);

        logger.LogInformation("Log results are added to log viewer.");
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "Hello world", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.EntriesCount > 0);
    }

    [Fact]
    public async Task CurrentRun_SubscribesToLiveConsoleLogs()
    {
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var liveSubscriptionTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveConsoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var repositoryConsoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var repositorySubscriptionCount = 0;
        var liveClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: resourceName =>
            {
                liveSubscriptionTcs.TrySetResult(resourceName);
                return liveConsoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        var currentResourceRepository = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ =>
            {
                Interlocked.Increment(ref repositorySubscriptionCount);
                return repositoryConsoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(liveClient, resourceRepository: currentResourceRepository);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var cut = RenderConsoleLogsPage(viewport, testResource.Name);

        Assert.Equal(testResource.Name, await liveSubscriptionTcs.Task.DefaultTimeout());
        Assert.Equal(0, Volatile.Read(ref repositorySubscriptionCount));

        liveConsoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "Live log", IsErrorMessage: false)]);
        cut.WaitForState(() => cut.Instance._logEntries.EntriesCount == 1);
        Assert.Equal("Live log", Assert.Single(cut.Instance._logEntries.GetEntries()).RawContent);
    }

    [Theory]
    [InlineData(false, "Console logs weren't captured for this run. Console logs are only captured if this page is visited while the AppHost is running.")]
    [InlineData(true, "No logs found")]
    public void HistoricalRun_NoLogs_DisplaysCaptureStatus(bool consoleLogsWereLoaded, string expectedMessage)
    {
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        testResource.ConsoleLogsLoaded = consoleLogsWereLoaded;
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>(),
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            initialResources: [testResource],
            isReadOnly: true);
        SetupConsoleLogsServices(dashboardClient);

        var cut = RenderConsoleLogsPage(CreateViewport(isDesktop: true), testResource.Name);

        var emptyMessage = cut.WaitForElement(".console-empty-message", TimeSpan.FromSeconds(3));
        Assert.Equal(expectedMessage, emptyMessage.TextContent.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchFilter_UpdatesLogViewerFilterAndVisibleLogs(bool isDesktop)
    {
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        var viewport = CreateViewport(isDesktop);
        SetupConsoleLogsServices(dashboardClient);
        var dialogProvider = isDesktop ? null : RenderDialogProvider(viewport);

        var cut = RenderConsoleLogsPage(viewport, resourceName: "test-resource");
        var instance = cut.Instance;
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);

        consoleLogsChannel.Writer.TryWrite([
            new ResourceLogLine(1, "apple log", IsErrorMessage: false),
            new ResourceLogLine(2, "banana log", IsErrorMessage: false)
        ]);

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".log-content").Count));

        var search = isDesktop
            ? Assert.Single(cut.FindComponents<FluentTextInput>())
            : OpenMobileToolbarAndFindSearch(cut, dialogProvider!);
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("banana"));

        cut.WaitForAssertion(() =>
        {
            var logViewer = Assert.Single(cut.FindComponents<LogViewer>());
            Assert.Equal("banana", logViewer.Instance.FilterText);

            var content = Assert.Single(cut.FindAll(".log-content"));
            Assert.Contains("banana log", content.TextContent);
        });
    }

    [Fact]
    public void SearchFilter_MobileHasVisibleLabel()
    {
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        var viewport = CreateViewport(isDesktop: false);
        SetupConsoleLogsServices(dashboardClient);
        var dialogProvider = RenderDialogProvider(viewport);

        var cut = RenderConsoleLogsPage(viewport, resourceName: "test-resource");
        cut.WaitForState(() => cut.Instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);

        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ControlsStrings>>();
        var search = OpenMobileToolbarAndFindSearch(cut, dialogProvider);

        Assert.Equal(loc[nameof(Resources.ControlsStrings.FilterPlaceholder)].Value, search.Instance.Label);
    }

    [Fact]
    public async Task ReadingLogs_ErrorDuringRead_SetStatusAndLog()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var subscribedResourceNameTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                subscribedResourceNameTcs.TrySetResult(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert
        logger.LogInformation("Resource and subscription should be set immediately on first render.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        var subscribedResource = await subscribedResourceNameTcs.Task;
        Assert.Equal("test-resource", subscribedResource);

        logger.LogInformation("Throw error from console logs subscription.");
        consoleLogsChannel.Writer.Complete(new InvalidOperationException("Error!"));

        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs)]);
    }

    [Fact]
    public async Task ReadingLogs_ErrorDuringReadAfterDispose_StatusUnchanged()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var subscribedResourceNameTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                subscribedResourceNameTcs.TrySetResult(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert
        logger.LogInformation("Resource and subscription should be set immediately on first render.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        var subscribedResource = await subscribedResourceNameTcs.Task;
        Assert.Equal("test-resource", subscribedResource);

        await instance.DisposeAsync().DefaultTimeout();

        logger.LogInformation("Throw error from console logs subscription.");
        consoleLogsChannel.Writer.Complete(new InvalidOperationException("Error!"));

        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);
    }

    [Fact]
    public async Task ClearLogEntries_AllResources_LogsFilteredOut()
    {
        // Arrange
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        var timeProvider = new TestTimeProvider();

        SetupConsoleLogsServices(dashboardClient, timeProvider: timeProvider);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert
        logger.LogInformation("Waiting for selected resource.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        logger.LogInformation("Log results are added to log viewer.");
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "2025-02-08T10:16:08Z Hello world", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.EntriesCount > 0);

        // Set current time to the date of the first entry so all entries are cleared.
        var earliestEntry = instance._logEntries.GetEntries()[0];
        timeProvider.UtcNow = earliestEntry.Timestamp!.Value;

        logger.LogInformation("Clear current entries.");
        cut.Find(".clear-button").Click();

        cut.WaitForElement("#clear-menu-all");
        var clearMenu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Items.Any(i => i.Id == "clear-menu-all"));
        var clearAllMenuItem = clearMenu.Instance.Items.Single(i => i.Id == "clear-menu-all");
        Assert.NotNull(clearAllMenuItem.OnClick);
        await cut.InvokeAsync(clearAllMenuItem.OnClick);
        cut.Render();

        cut.WaitForState(() => instance._logEntries.EntriesCount == 0);
        var clearedConsoleLogs = Assert.Single(dashboardClient.ClearedConsoleLogs);
        Assert.Collection(
            clearedConsoleLogs.ResourceNames,
            resourceName => Assert.Equal(testResource.Name, resourceName));
        Assert.Equal(timeProvider.UtcNow.UtcDateTime, clearedConsoleLogs.ClearDate);

        logger.LogInformation("New log results are added to log viewer.");
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(2, "2025-03-08T10:16:08Z Hello world", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.EntriesCount > 0);
    }

    [Fact]
    public async Task ClearLogEntries_SelectedResource_DeletesPersistedLogsAndUpdatesFilter()
    {
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var selectedResource = ModelTestHelpers.CreateResource(resourceName: "selected-resource", state: KnownResourceState.Running);
        var otherResource = ModelTestHelpers.CreateResource(resourceName: "other-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [selectedResource, otherResource]);
        var timeProvider = new TestTimeProvider
        {
            UtcNow = new DateTime(2025, 2, 8, 10, 16, 8, DateTimeKind.Utc)
        };
        SetupConsoleLogsServices(dashboardClient, timeProvider: timeProvider);

        var cut = RenderConsoleLogsPage(CreateViewport(isDesktop: true), selectedResource.Name);
        cut.WaitForState(() => cut.Instance.PageViewModel.SelectedResource.Id?.InstanceId == selectedResource.Name);

        cut.Find(".clear-button").Click();
        cut.WaitForElement("#clear-menu-resource");
        var clearMenu = cut.FindComponents<AspireMenu>().Single(menu => menu.Instance.Items.Any(item => item.Id == "clear-menu-resource"));
        var clearResourceMenuItem = clearMenu.Instance.Items.Single(item => item.Id == "clear-menu-resource");
        Assert.NotNull(clearResourceMenuItem.OnClick);
        await cut.InvokeAsync(clearResourceMenuItem.OnClick);

        var clearedConsoleLogs = Assert.Single(dashboardClient.ClearedConsoleLogs);
        Assert.Collection(
            clearedConsoleLogs.ResourceNames,
            resourceName => Assert.Equal(selectedResource.Name, resourceName));
        Assert.Equal(timeProvider.UtcNow.UtcDateTime, clearedConsoleLogs.ClearDate);
        Assert.Equal(timeProvider.UtcNow.UtcDateTime, Services.GetRequiredService<ConsoleLogsManager>().GetFilterDate(selectedResource.Name));
        Assert.Null(Services.GetRequiredService<ConsoleLogsManager>().GetFilterDate(otherResource.Name));
    }

    [Fact]
    public async Task ConsoleLogsManager_ClearLogs_LogsFilteredOutAsync()
    {
        // Arrange
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        var timeProvider = new TestTimeProvider();

        SetupConsoleLogsServices(dashboardClient, timeProvider: timeProvider);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);
        var consoleLogsManager = Services.GetRequiredService<ConsoleLogsManager>();

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert
        Assert.Single(consoleLogsManager.GetSubscriptions());

        logger.LogInformation("Waiting for selected resource.");
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForState(() => instance.PageViewModel.Status == loc[nameof(Resources.ConsoleLogs.ConsoleLogsWatchingLogs)]);

        logger.LogInformation("Log results are added to log viewer.");
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, "2025-02-08T10:16:08Z Hello world", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.EntriesCount > 0);

        // Set current time to the date of the first entry so all entries are cleared.
        var earliestEntry = instance._logEntries.GetEntries()[0];
        timeProvider.UtcNow = earliestEntry.Timestamp!.Value;

        await consoleLogsManager.UpdateFiltersAsync(new ConsoleLogsFilters { FilterAllLogsDate = earliestEntry.Timestamp!.Value, FilterResourceLogsDates = new Dictionary<string, DateTime>() });

        cut.WaitForState(() => instance._logEntries.EntriesCount == 0);

        logger.LogInformation("New log results are added to log viewer.");
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(2, "2025-03-08T10:16:08Z Hello world", IsErrorMessage: false)]);
        cut.WaitForState(() => instance._logEntries.EntriesCount > 0);
    }

    [Fact]
    public async Task NavigateBack_AfterLogsDeleted_ReplayedLogsBeforeClearDateRemainFiltered()
    {
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);
        SetupConsoleLogsServices(dashboardClient);

        var clearDate = new DateTime(2025, 2, 8, 10, 16, 8, DateTimeKind.Utc);
        await dashboardClient.ClearConsoleLogsAsync([testResource.Name], clearDate);
        var consoleLogsManager = Services.GetRequiredService<ConsoleLogsManager>();
        await consoleLogsManager.UpdateFiltersAsync(ConsoleLogsFilters.Default.WithResourceCleared(testResource.Name, clearDate));

        var cut = RenderConsoleLogsPage(CreateViewport(isDesktop: true), testResource.Name);
        cut.WaitForState(() => cut.Instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);

        var clearedLog = "2025-02-08T10:16:08Z Cleared log";
        var newLog = "2025-02-08T10:16:09Z New log";
        consoleLogsChannel.Writer.TryWrite([
            new ResourceLogLine(1, clearedLog, IsErrorMessage: false),
            new ResourceLogLine(2, newLog, IsErrorMessage: false)
        ]);

        cut.WaitForAssertion(() =>
        {
            var logEntry = Assert.Single(cut.Instance._logEntries.GetEntries());
            Assert.Equal(newLog, logEntry.RawContent);
        });
    }

    [Fact]
    public void MenuButtons_SelectedResourceChanged_ButtonsUpdated()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(
            resourceName: "test-resource",
            state: KnownResourceState.Running,
            commands: [new CommandViewModel("test-name", CommandViewModelState.Enabled, "test-displayname", "test-displaydescription", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: string.Empty, iconVariant: IconVariant.Regular)]);
        var subscribedResourceNameTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                subscribedResourceNameTcs.TrySetResult(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act 1
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        // Assert 1
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);

        cut.WaitForAssertion(() =>
        {
            var highlightedCommands = cut.FindAll(".highlighted-command");
            Assert.Single(highlightedCommands);
        });

        // Act 2
        testResource = ModelTestHelpers.CreateResource(
            resourceName: "test-resource",
            state: KnownResourceState.Running,
            commands: []);
        resourceChannel.Writer.TryWrite([
            new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, testResource)
        ]);

        // Assert 2
        cut.WaitForAssertion(() =>
        {
            var highlightedCommands = cut.FindAll(".highlighted-command");
            Assert.Empty(highlightedCommands);
        });
    }

    [Fact]
    public void DashboardReadOnly_DisablesCommandButNotTelemetryActions()
    {
        var resource = ModelTestHelpers.CreateResource(
            resourceName: "test-resource",
            state: KnownResourceState.Running,
            commands:
            [
                new CommandViewModel(
                    "test-command",
                    CommandViewModelState.Enabled,
                    "Test command",
                    "Test command description",
                    confirmationMessage: "",
                    argumentInputs: [],
                    isHighlighted: true,
                    iconName: string.Empty,
                    iconVariant: IconVariant.Regular)
            ]);
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: _ => Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>(),
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            initialResources: [resource],
            isReadOnly: true);
        SetupConsoleLogsServices(dashboardClient);
        var viewport = CreateViewport(isDesktop: true);

        var cut = RenderConsoleLogsPage(viewport, resource.Name);

        cut.WaitForAssertion(() =>
        {
            var commandButton = cut.Find(".highlighted-command");
            Assert.True(commandButton.HasAttribute("disabled"));

            var clearButton = Assert.Single(
                cut.FindComponents<FluentButton>(),
                button => string.Equals(button.Instance.Class, "clear-button", StringComparison.Ordinal));
            Assert.False(clearButton.Instance.Disabled);

            var pauseButton = Assert.Single(cut.FindComponents<PauseIncomingDataSwitch>());
            Assert.False(pauseButton.Instance.Disabled);
        });
    }

    [Fact]
    public async Task ExecuteCommand_DelayExecuting_IsExecutingReturnsTrueWhileRunning()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(
            resourceName: "test-resource",
            state: KnownResourceState.Running,
            commands: [new CommandViewModel("test-name", CommandViewModelState.Enabled, "test-displayname", "test-displaydescription", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: string.Empty, iconVariant: IconVariant.Regular)]);
        var subscribedResourceNameTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var resourceCommandChannel = Channel.CreateUnbounded<ResourceCommandResponseViewModel>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name =>
            {
                subscribedResourceNameTcs.TrySetResult(name);
                return consoleLogsChannel;
            },
            resourceChannelProvider: () => resourceChannel,
            resourceCommandsChannel: resourceCommandChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        var dashboardCommandExecutor = Services.GetRequiredService<DashboardCommandExecutor>();

        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        AngleSharp.Dom.IElement highlightedCommand = default!;
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);
        cut.WaitForAssertion(() =>
        {
            var highlightedCommands = cut.FindAll(".highlighted-command");
            highlightedCommand = Assert.Single(highlightedCommands);
        });

        // Act
        highlightedCommand.Click();

        // Assert
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => dashboardCommandExecutor.IsExecuting("test-resource", "test-name"), "Command start executing");

        resourceCommandChannel.Writer.TryWrite(new ResourceCommandResponseViewModel
        {
            Kind = ResourceCommandResponseKind.Succeeded
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => !dashboardCommandExecutor.IsExecuting("test-resource", "test-name"), "Command finish executing");
    }

    [Fact]
    public void PauseResumeButton_TogglePauseResume_LogsPausedAndResumed()
    {
        // Arrange
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var pauseManager = Services.GetRequiredService<PauseManager>();
        var timeProvider = Services.GetRequiredService<BrowserTimeProvider>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();
        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var browserTimeProvider = Services.GetRequiredService<BrowserTimeProvider>();
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        // Act
        var cut = Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, "test-resource");
            builder.Add(p => p.ViewportInformation, viewport);
        });

        var instance = cut.Instance;

        // Assert initial state
        cut.WaitForState(() => instance.PageViewModel.SelectedResource.Id?.InstanceId == testResource.Name);

        logger.LogInformation("Check logs are empty.");
        PrintCurrentLogEntries(cut.Instance._logEntries);
        Assert.Empty(cut.Instance._logEntries.GetEntries());

        logger.LogInformation("Pause logs.");
        var pauseResumeButton = cut.FindComponent<PauseIncomingDataSwitch>().WaitForElement("fluent-button");
        pauseResumeButton.Click();
        cut.WaitForAssertion(() =>
        {
            Assert.True(pauseManager.ConsoleLogsPaused);
            var activePause = pauseManager.ConsoleLogPauseIntervals[^1];
            var pauseWarning = cut.FindComponent<PauseWarning>();
            Assert.Equal(activePause.Start, pauseWarning.Instance.PausedAt);
            Assert.Equal("Console logs capture paused now", pauseWarning.Find(".pause-warning-message").TextContent.Trim());
            Assert.Single(cut.Find("footer").QuerySelectorAll(".pause-warning"));
        });

        logger.LogInformation("Wait for pause log.");
        var pauseConsoleLogLine = cut.WaitForElement(".log-pause");

        logger.LogInformation("Adding filtered logs during pause.");
        // Add new logs while paused and assert that the log viewer shows correct filtered count
        var pauseContent = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffK} Log while paused";
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(1, pauseContent, IsErrorMessage: false)]);
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(2, pauseContent, IsErrorMessage: false)]);
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(3, pauseContent, IsErrorMessage: false)]);

        logger.LogInformation("Assert that the only log is still the pause log.");
        cut.WaitForAssertion(() =>
        {
            var pauseLog = Assert.Single(cut.Instance._logEntries.GetEntries());
            Assert.Equal(
                string.Format(
                    loc[Resources.ConsoleLogs.ConsoleLogsPauseActive],
                    FormatHelpers.FormatTimeWithOptionalDate(timeProvider, pauseLog.Pause!.StartTime, MillisecondsDisplay.Truncated),
                    3),
                pauseConsoleLogLine.TextContent);
        });

        logger.LogInformation("Resume logs.");
        // Check that
        // - the pause line has been replaced with pause details
        // - the log viewer shows the new log
        // - the log viewer does not show the discarded log
        pauseResumeButton.Click();
        cut.WaitForAssertion(() =>
        {
            Assert.False(pauseManager.ConsoleLogsPaused);
            Assert.False(cut.HasComponent<PauseWarning>());
        });

        logger.LogInformation("Assert that pause log has expected content.");
        cut.WaitForAssertion(() =>
        {
            PrintCurrentLogEntries(cut.Instance._logEntries);

            var pauseEntry = Assert.Single(cut.Instance._logEntries.GetEntries());
            var pause = pauseEntry.Pause;
            Assert.NotNull(pause);
            Assert.NotNull(pause.EndTime);
            Assert.Equal(
                string.Format(
                    loc[Resources.ConsoleLogs.ConsoleLogsPauseDetails],
                    FormatHelpers.FormatTimeWithOptionalDate(timeProvider, pause.StartTime, MillisecondsDisplay.Truncated),
                    FormatHelpers.FormatTimeWithOptionalDate(timeProvider, pause.EndTime.Value, MillisecondsDisplay.Truncated),
                    3),
                pauseConsoleLogLine.TextContent);
        });

        logger.LogInformation("Write a new log after resume.");
        var resumeContent = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffK} Log after resume";
        consoleLogsChannel.Writer.TryWrite([new ResourceLogLine(4, resumeContent, IsErrorMessage: false)]);

        logger.LogInformation("Assert that log entries discarded aren't in log viewer and log entries that should be logged are in log viewer.");
        cut.WaitForAssertion(() =>
        {
            var logViewer = cut.FindComponent<LogViewer>();
            PrintCurrentLogEntries(logViewer.Instance.LogEntries!);

            var newLog = Assert.Single(logViewer.Instance.LogEntries!.GetEntries(), e => e.RawContent == resumeContent);
            // We discarded one log while paused, so the new log should be line 3, skipping one
            Assert.Equal(4, newLog.LineNumber);
            Assert.DoesNotContain(pauseContent, logViewer.Instance.LogEntries!.GetEntries().Select(e => e.RawContent));
        });

        void PrintCurrentLogEntries(LogEntries logEntries)
        {
            logger.LogInformation($"Log entries count: {logEntries.EntriesCount}");

            foreach (var logEntry in logEntries.GetEntries())
            {
                logger.LogInformation($"Log line. Type = {logEntry.Type}, Raw content = {logEntry.RawContent ?? "no content"}, Pause content: {logEntry.Pause?.GetDisplayText(loc, browserTimeProvider) ?? "n/a"}");
            }
        }
    }

    [Fact]
    public async Task UtcTimestampsMenuItem_HiddenWhenShowTimestampsDisabled_ShownWhenEnabled()
    {
        var testResource = ModelTestHelpers.CreateResource(resourceName: "test-resource", state: KnownResourceState.Running);
        var consoleLogsChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>();
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            consoleLogsChannelProvider: name => consoleLogsChannel,
            resourceChannelProvider: () => resourceChannel,
            initialResources: [testResource]);

        SetupConsoleLogsServices(dashboardClient);

        var viewport = CreateViewport(isDesktop: true);
        var cut = RenderConsoleLogsPage(viewport, "test-resource");

        cut.WaitForState(() => cut.Instance.PageViewModel.SelectedResource?.Id?.InstanceId == "test-resource");

        // Timestamps are hidden by default, so the UTC option is not offered.
        cut.WaitForAssertion(() => Assert.Equal(
            new[]
            {
                Resources.ConsoleLogs.DownloadLogs,
                Resources.ConsoleLogs.ConsoleLogsTimestampShow,
                Resources.ConsoleLogs.ConsoleLogsNoWrapLogs
            },
            cut.Instance.LogsMenuItemsForTest.Where(i => !i.IsDivider).Select(i => i.Text)));

        var showTimestampsItem = cut.Instance.LogsMenuItemsForTest.Single(i => i.Text == Resources.ConsoleLogs.ConsoleLogsTimestampShow);
        Assert.NotNull(showTimestampsItem.OnClick);
        await cut.InvokeAsync(showTimestampsItem.OnClick);

        cut.WaitForAssertion(() => Assert.Equal(
            new[]
            {
                Resources.ConsoleLogs.DownloadLogs,
                Resources.ConsoleLogs.ConsoleLogsTimestampHide,
                Resources.ConsoleLogs.ConsoleLogsTimestampShowUtc,
                Resources.ConsoleLogs.ConsoleLogsNoWrapLogs
            },
            cut.Instance.LogsMenuItemsForTest.Where(i => !i.IsDivider).Select(i => i.Text)));
    }

    private void SetupConsoleLogsServices(TestDashboardClient? dashboardClient = null, TestTimeProvider? timeProvider = null, IResourceRepository? resourceRepository = null)
    {
        FluentUISetupHelpers.SetupFluentDialogProvider(this);
        FluentUISetupHelpers.SetupFluentDivider(this);
        FluentUISetupHelpers.SetupFluentInputLabel(this);
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentSearch(this);
        FluentUISetupHelpers.SetupFluentKeyCode(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchor(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentToolbar(this);

        JSInterop.SetupVoid("focusElement", _ => true).SetVoidResult();

        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);

        var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(_testOutputHelper);

        Services.AddSingleton<ILoggerFactory>(loggerFactory);
        Services.AddSingleton<IconResolver>();
        Services.AddSingleton<IDashboardClient>(dashboardClient ?? new TestDashboardClient());
        Services.AddScoped<DashboardCommandExecutor>();
        Services.AddSingleton<ConsoleLogsManager>();

        if (resourceRepository is not null)
        {
            // Registered after AddCommonDashboardServices, which otherwise forwards IResourceRepository to IDashboardClient.
            Services.AddSingleton(resourceRepository);
        }

        FluentUISetupHelpers.SetupFluentUIComponents(this);
    }

    private IRenderedComponent<Components.Pages.ConsoleLogs> RenderConsoleLogsPage(ViewportInformation viewport, string resourceName)
    {
        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(viewport);

        return Render<Components.Pages.ConsoleLogs>(builder =>
        {
            builder.Add(p => p.ResourceName, resourceName);
            builder.Add(p => p.ViewportInformation, viewport);
        });
    }

    private static ViewportInformation CreateViewport(bool isDesktop)
    {
        return new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
    }

    private static IRenderedComponent<FluentTextInput> OpenMobileToolbarAndFindSearch(IRenderedComponent<Components.Pages.ConsoleLogs> cut, IRenderedComponent<IComponent> dialogProvider)
    {
        cut.Find(".mobile-toolbar").Click();

        dialogProvider.WaitForAssertion(() => Assert.Single(dialogProvider.FindComponents<FluentTextInput>()));

        return Assert.Single(dialogProvider.FindComponents<FluentTextInput>());
    }

    private IRenderedComponent<IComponent> RenderDialogProvider(ViewportInformation viewport)
    {
        return Render(builder =>
        {
            builder.OpenComponent<CascadingValue<ViewportInformation>>(0);
            builder.AddAttribute(1, nameof(CascadingValue<ViewportInformation>.Value), viewport);
            builder.AddAttribute(2, nameof(CascadingValue<ViewportInformation>.ChildContent), (RenderFragment)(childBuilder =>
            {
                childBuilder.OpenComponent<FluentDialogProvider>(0);
                childBuilder.CloseComponent();
            }));
            builder.CloseComponent();
        });
    }
}
