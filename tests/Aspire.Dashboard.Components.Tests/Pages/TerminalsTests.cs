// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Reflection;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class TerminalsTests : DashboardTestContext
{
    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.ScrollPageCases), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Render_UsesLocalizedTerminalCopyLabel(string cultureName, bool legacy, bool scoped) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, () =>
        {
            var storage = new TestSessionStorage();
            TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")), storage);
            var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
            Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
            var page = legacy
                ? typeof(Terminals).Assembly.GetType("Aspire.Dashboard.Components.Legacy.Pages.Terminals", throwOnError: true)!
                : typeof(Terminals);
            var path = DashboardUrls.TerminalsUrl(scoped ? "shell" : null);
            Services.GetRequiredService<NavigationManager>().NavigateTo(legacy ? $"/legacy{path}" : path);
            var cut = Render<DynamicComponent>(p => p
                .AddCascadingValue(viewport)
                .Add(c => c.Type, page)
                .Add(c => c.Parameters, scoped ? new Dictionary<string, object> { [nameof(Terminals.ResourceName)] = "shell" } : null));

            cut.WaitForAssertion(() =>
            {
                if (!scoped)
                {
                    Assert.Equal(Resources.TerminalStrings.TerminalsSelectAResource, cut.Find("[role='status']").TextContent.Trim());
                    return;
                }

                var copy = cut.Find(".terminal-selection-copy");
                Assert.Equal(Resources.ControlsStrings.GridValueCopyToClipboard, copy.GetAttribute("aria-label"));
                Assert.Equal(Resources.ControlsStrings.GridValueCopyToClipboard, copy.GetAttribute("data-tooltip"));
            });
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ModernLayout_RendersFullTerminalForTheRouteSelection(bool isDesktop)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first-instance", displayName: "first", autoFit: true),
            TerminalSetupHelpers.CreateTerminalResource("second", autoFit: false));
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var storage = Assert.IsType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        storage.OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
            ? (true, new Terminals.TerminalsPageState("second")) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        string? resourceName = "first";
        navigation.NavigateTo(DashboardUrls.TerminalsUrl(resourceName) + "#output");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), resourceName);
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("http://localhost/terminals/resource/first#output", navigation.Uri);
            Assert.Equal(ResourceTab.Terminal, cut.Instance.ViewModel.CurrentTab);
            var viewer = cut.FindComponent<TerminalView>().Instance;
            Assert.Equal("first-instance", viewer.ResourceName);
            Assert.False(viewer.Chromeless);
            Assert.False(viewer.Embedded);
            Assert.True(viewer.ShowDimensionsPicker);
            Assert.True(viewer.ShowOpenInWindow);
            Assert.True(viewer.AutoFit);
        });
        Assert.Empty(cut.FindComponents<ResourceSelect>());

        resourceName = "second";
        navigation.NavigateTo(DashboardUrls.TerminalsUrl(resourceName));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("http://localhost/terminals/resource/second", navigation.Uri);
            Assert.Equal(["second"], cut.Instance.ViewModel.SelectedResourceNames);
            var viewer = cut.FindComponent<TerminalView>().Instance;
            Assert.Equal("second", viewer.ResourceName);
            Assert.False(viewer.AutoFit);
        });

        storage.OnSetAsync = (key, _) =>
        {
            if (key == BrowserStorageKeys.TerminalsPageState)
            {
                navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("second"));
            }
        };
        var page = cut.FindComponent<Terminals>().Instance;
        await cut.InvokeAsync(() => page.UpdateViewModelFromQueryAsync(page.PageViewModel));
        Assert.Equal("http://localhost/resources/second", navigation.Uri);
        storage.OnSetAsync = null;

        // The layout can update the outgoing page's cascading parameters before the router replaces its body.
        cut.Render();
        Assert.Equal("http://localhost/resources/second", navigation.Uri);

        await cut.InvokeAsync(() => cut.FindComponent<Terminals>().Instance.DisposeAsync().AsTask());
        Assert.Empty(client.ClosedTerminals);
    }

    [Fact]
    public void ModernLayout_HiddenResourceLink_OpensTerminalWithoutRevealingResource()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("hidden-instance", displayName: "hidden", hidden: true),
            TerminalSetupHelpers.CreateTerminalResource("visible"));
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var navigation = Services.GetRequiredService<NavigationManager>();
        var url = DashboardUrls.TerminalsUrl("hidden");
        navigation.NavigateTo(url);

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "hidden");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("hidden-instance", cut.FindComponent<TerminalView>().Instance.ResourceName);
            Assert.Equal(navigation.ToAbsoluteUri(url).AbsoluteUri, navigation.Uri);
            Assert.Equal(["visible"], cut.Instance.ViewModel.GetPaneRows().Select(r => r.Resource.Name));
        });
    }

    [Fact]
    public void ModernLayout_DoesNotRestoreSavedTerminalWhenNoResourceIsSelected()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var storage = Assert.IsType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        storage.OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
            ? (true, new Terminals.TerminalsPageState("shell")) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TerminalsUrl());

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(Resources.TerminalStrings.TerminalsSelectAResource,
            cut.Find(".resource-terminal-page [role='status']").TextContent.Trim()));
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("http://localhost/terminals", navigation.Uri);
    }

    [Fact]
    public void ModernLayout_SelectedResourceWithoutTerminal_KeepsSelectionAndExplains()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("shell"),
            ModelTestHelpers.CreateResource("cache")));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TerminalsUrl("cache"));

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "cache");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(Resources.TerminalStrings.TerminalsResourceHasNoTerminal,
            cut.Find(".resource-terminal-page [role='status']").TextContent.Trim()));
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("http://localhost/terminals/resource/cache", navigation.Uri);
    }

    [Fact]
    public async Task ModernLayout_RoutedResourceUpdates_KeepRouteWhenNoResourceHasTerminal()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        // The layout and the page each subscribe to resources, so every subscription gets its own channel.
        var channels = new List<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var client = new TestDashboardClient(isEnabled: true, initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                lock (channels)
                {
                    channels.Add(channel);
                }
                return channel;
            });
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var navigation = Services.GetRequiredService<NavigationManager>();
        const string url = "http://localhost/terminals/resource/cache";
        navigation.NavigateTo(url);

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "cache");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(Resources.TerminalStrings.TerminalsResourceHasNoTerminal, GetStatusText(cut)));
        Assert.Equal(url, navigation.Uri);

        await BroadcastAsync(new(ResourceViewModelChangeType.Upsert, TerminalSetupHelpers.CreateTerminalResource("cache")));
        cut.WaitForAssertion(() => Assert.Equal("cache", cut.FindComponent<TerminalView>().Instance.ResourceName));
        Assert.Equal(url, navigation.Uri);

        await BroadcastAsync(new(ResourceViewModelChangeType.Delete, TerminalSetupHelpers.CreateTerminalResource("cache")));
        cut.WaitForAssertion(() => Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, Resources.Resources.ResourceOverviewNotFound, "cache"), GetStatusText(cut)));
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal(url, navigation.Uri);

        async Task BroadcastAsync(ResourceViewModelChange change)
        {
            Channel<IReadOnlyList<ResourceViewModelChange>>[] subscribers;
            lock (channels)
            {
                subscribers = [.. channels];
            }
            foreach (var channel in subscribers)
            {
                await channel.Writer.WriteAsync([change]);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ModernLayout_RoutedDisplayName_KeepsResolvedInstanceWhenReplicaWithSameDisplayNameArrives(bool firstHasTerminal)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        // The layout and the page each subscribe to resources, so every subscription gets its own channel.
        var channels = new List<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var first = firstHasTerminal
            ? TerminalSetupHelpers.CreateTerminalResource("shell-first", displayName: "shell")
            : ModelTestHelpers.CreateResource("shell-first", displayName: "shell");
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [first],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                lock (channels)
                {
                    channels.Add(channel);
                }
                return channel;
            });
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TerminalsUrl("shell"));

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "shell");
            builder.CloseComponent();
        }));
        if (firstHasTerminal)
        {
            cut.WaitForAssertion(() => Assert.Equal("shell-first", cut.FindComponent<TerminalView>().Instance.ResourceName));
        }
        else
        {
            cut.WaitForAssertion(() => Assert.Equal(Resources.TerminalStrings.TerminalsResourceHasNoTerminal, GetStatusText(cut)));
        }
        cut.WaitForAssertion(() =>
        {
            lock (channels)
            {
                Assert.Equal(2, channels.Count);
            }
        });

        Channel<IReadOnlyList<ResourceViewModelChange>>[] subscribers;
        lock (channels)
        {
            subscribers = [.. channels];
        }
        foreach (var channel in subscribers)
        {
            await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, TerminalSetupHelpers.CreateTerminalResource("shell-second", displayName: "shell"))]);
        }

        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.ViewModel.GetPaneRows().Count()));
        // The name is now ambiguous. The page keeps the instance it showed, and doesn't switch to the new one.
        if (firstHasTerminal)
        {
            cut.WaitForAssertion(() => Assert.Equal("shell-first", cut.FindComponent<TerminalView>().Instance.ResourceName));
        }
        else
        {
            cut.WaitForAssertion(() => Assert.Equal(
                string.Format(CultureInfo.CurrentCulture, Resources.Resources.ResourceOverviewNotFound, "shell"), GetStatusText(cut)));
            Assert.Empty(cut.FindComponents<TerminalView>());
        }
    }

    [Fact]
    public void ModernLayout_RouteToResourceWithoutTerminal_DoesNotShowTerminalWithSameDisplayName()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(
            ModelTestHelpers.CreateResource("shell"),
            TerminalSetupHelpers.CreateTerminalResource("shell-terminal", displayName: "shell")));
        var navigation = Services.GetRequiredService<NavigationManager>();
        const string url = "http://localhost/terminals/resource/shell";
        navigation.NavigateTo(url);

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "shell");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(Resources.TerminalStrings.TerminalsResourceHasNoTerminal, GetStatusText(cut)));
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal(url, navigation.Uri);
    }

    [Fact]
    public async Task ModernLayout_RoutedResourceArrivesWhileSavingState_KeepsRoute()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        // The layout and the page each subscribe to resources, so every subscription gets its own channel.
        var channels = new List<Channel<IReadOnlyList<ResourceViewModelChange>>>();
        var client = new TestDashboardClient(isEnabled: true, initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
                lock (channels)
                {
                    channels.Add(channel);
                }
                return channel;
            });
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var storage = Assert.IsType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        // Hold the first save of the page state open so the routed resource arrives while the page awaits it.
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.OnSetTaskAsync = (key, _) =>
        {
            if (key != BrowserStorageKeys.TerminalsPageState || !saveStarted.TrySetResult())
            {
                return Task.CompletedTask;
            }
            return releaseSave.Task;
        };
        var navigation = Services.GetRequiredService<NavigationManager>();
        const string url = "http://localhost/terminals/resource/api";
        navigation.NavigateTo(url);

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "api");
            builder.CloseComponent();
        }));
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() =>
        {
            lock (channels)
            {
                Assert.Equal(2, channels.Count);
            }
        });

        Channel<IReadOnlyList<ResourceViewModelChange>>[] subscribers;
        lock (channels)
        {
            subscribers = [.. channels];
        }
        foreach (var channel in subscribers)
        {
            await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, TerminalSetupHelpers.CreateTerminalResource("api"))]);
        }
        cut.WaitForAssertion(() => Assert.Equal("api", cut.FindComponent<TerminalView>().Instance.ResourceName));

        releaseSave.SetResult();
        await cut.InvokeAsync(() => { });
        Assert.Equal(url, navigation.Uri);
        Assert.Equal("api", cut.FindComponent<TerminalView>().Instance.ResourceName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernLayout_RouteWithoutResource_ReportsNotFoundUnlessTelemetrySource(bool telemetrySource)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        // The telemetry helper sends data for a source named "test".
        const string resourceName = "test";
        if (telemetrySource)
        {
            await TelemetryHelpSetupHelpers.AddSignalAsync(Services.GetRequiredService<SqliteTelemetryRepository>(), AspireDataType.StructuredLogs);
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TerminalsUrl(resourceName));

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), resourceName);
            builder.CloseComponent();
        }));

        var expected = telemetrySource
            ? Resources.TerminalStrings.TerminalsResourceHasNoTerminal
            : string.Format(CultureInfo.CurrentCulture, Resources.Resources.ResourceOverviewNotFound, resourceName);
        cut.WaitForAssertion(() => Assert.Equal(expected, GetStatusText(cut)));
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal([resourceName], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("http://localhost/terminals/resource/test", navigation.Uri);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ResourceSizingPreferenceDeterminesInitialAutoFit(bool? resourceAutoFit, bool expectedAutoFit)
    {
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell", autoFit: resourceAutoFit)));
        var cut = RenderPage("shell");

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(expectedAutoFit, cut.FindComponent<TerminalView>().Instance.AutoFit);
            var initialization = Assert.Single(JSInterop.Invocations, invocation => invocation.Identifier == "initTerminal");
            Assert.Equal(expectedAutoFit, Assert.IsType<TerminalViewOptions>(initialization.Arguments[3]).AutoFit);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialResources_PreservesExplicitOrSavedSelection(bool savedSelection)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resources = new List<ResourceViewModel>();
        var client = new TestDashboardClient(isEnabled: true, initialResources: resources, whenResourcesReady: ready.Task,
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        var storage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
                ? (true, new Terminals.TerminalsPageState("shell"))
                : (false, null)
        };
        TerminalsSetupHelpers.SetupPage(this, client, storage);
        var cut = RenderPage(savedSelection ? null : "shell");
        var navigation = Services.GetRequiredService<NavigationManager>();

        Assert.True(client.WhenConnected.IsCompleted);
        Assert.Equal(savedSelection ? "http://localhost/terminals" : "http://localhost/terminals/resource/shell", navigation.Uri);
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal(0, client.ResourceSubscriptionCount);

        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.LocationChanged += (_, _) => restored.TrySetResult();
        resources.Add(TerminalSetupHelpers.CreateTerminalResource("shell-instance", displayName: "shell"));
        ready.SetResult();
        if (savedSelection)
        {
            await restored.Task.WaitAsync(DefaultWaitTimeout);
            // bUnit doesn't run the Router after restoring a saved selection.
            cut.Render(builder => builder.Add(p => p.ResourceName, "shell"));
        }
        cut.WaitForAssertion(() =>
        {
            var viewer = cut.FindComponent<TerminalView>().Instance;
            Assert.Equal("shell-instance", viewer.ResourceName);
            Assert.Equal("shell", viewer.WindowResourceName);
            Assert.Equal("http://localhost/terminals/resource/shell", navigation.Uri);
        });
    }

    [Fact]
    public async Task InitialResources_EmptySnapshotRedirectsOnlyAfterReadiness()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(isEnabled: true, whenResourcesReady: ready.Task,
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        var navigation = Services.GetRequiredService<NavigationManager>();
        var redirected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.LocationChanged += (_, _) => redirected.TrySetResult();

        Assert.Equal("http://localhost/terminals/resource/shell", navigation.Uri);
        ready.SetResult();
        await redirected.Task.WaitAsync(DefaultWaitTimeout);
        Assert.Equal("http://localhost/", navigation.Uri);
        Assert.Empty(cut.FindComponents<TerminalView>());
    }

    [Theory]
    [InlineData("storage")]
    [InlineData("resources")]
    [InlineData("subscription")]
    public async Task DisposalDuringInitialization_DoesNotStartWatchOrNavigate(string phase)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(isEnabled: true,
            whenResourcesReady: phase == "resources" ? pending.Task : Task.CompletedTask,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>())
        {
            // Model a repository read already in flight that completes after cancellation.
            BeforeResourceSubscriptionAsync = _ => phase == "subscription" ? pending.Task : Task.CompletedTask
        };
        var storage = new TestSessionStorage
        {
            OnGetTaskAsync = async _ =>
            {
                if (phase == "storage")
                {
                    await pending.Task;
                }
                return (false, null);
            }
        };
        TerminalsSetupHelpers.SetupPage(this, client, storage);
        var cut = RenderPage("shell");
        var renderCount = cut.RenderCount;

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        pending.SetResult();
        cut.WaitForState(() => cut.RenderCount > renderCount);
        Assert.False(Renderer.UnhandledException.IsCompleted);
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Empty(client.ClosedTerminals);
    }

    [Fact]
    public async Task ModernLayout_DisposalDuringInitialization_DoesNotSubscribeToLayout()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")),
            services => services.AddSingleton<ISessionStorage>(new TestSessionStorage
            {
                OnGetTaskAsync = async _ =>
                {
                    await pending.Task;
                    return (false, null);
                }
            }));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.TerminalsUrl("shell"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), "shell");
            builder.CloseComponent();
        }));
        var page = cut.FindComponent<Terminals>();
        var renderCount = page.RenderCount;

        await cut.InvokeAsync(() => page.Instance.DisposeAsync().AsTask());
        pending.SetResult();
        page.WaitForState(() => page.RenderCount > renderCount);

        // A disposed page must not stay subscribed, or the layout keeps it alive and keeps calling its handler.
        var handlers = (typeof(ResourcesLayoutViewModel).GetField(nameof(ResourcesLayoutViewModel.ResourcesChanged), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cut.Instance.ViewModel) as Action)?.GetInvocationList() ?? [];
        Assert.All(handlers, handler => Assert.NotSame(page.Instance, handler.Target));
    }

    [Fact]
    public void InitialConnection_DoesNotRedirectBeforeSnapshotLoads()
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(isEnabled: true, whenConnected: connected.Task,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        Assert.Equal("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Empty(cut.FindComponents<TerminalView>());
        connected.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("shell", cut.FindComponent<TerminalView>().Instance.ResourceName));
    }

    [Theory]
    [InlineData("shell", true)]
    [InlineData("shell", false)]
    [InlineData("shell-gdkfxyqe", true)]
    [InlineData("shell-gdkfxyqe", false)]
    public async Task SingletonRoute_UsesDisplayNameLikeConsoleLogs(string resourceName, bool isDesktop)
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell-gdkfxyqe", displayName: "shell")), storage);
        var cut = RenderPage(resourceName, isDesktop);

        Assert.Equal("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("shell-gdkfxyqe", cut.Instance.PageViewModel.SelectedResource!.Id!.InstanceId);
        Assert.Equal("shell-gdkfxyqe", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.Equal("shell", cut.FindComponent<TerminalView>().Instance.WindowResourceName);
        Assert.Equal("shell", cut.Find(".terminal-title").TextContent);
        Assert.Equal("shell", saved?.SelectedResource);
        Assert.Equal("/terminals/resource/shell",
            cut.Instance.GetUrlFromSerializableViewModel(new("shell-gdkfxyqe")));

        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.Equal("http://localhost/terminal-window/resource/shell?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.Equal("resource:shell", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [Fact]
    public async Task SelectingSingleton_PersistsDisplayNameAndEscapesUrl()
    {
        const string displayName = "shell #1/?%+";
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell-gdkfxyqe", displayName: displayName)), storage);
        var cut = RenderPage(null);
        var selector = cut.FindComponent<ResourceSelect>();

        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));

        Assert.Equal("http://localhost/terminals/resource/shell%20%231%2F%3F%25%2B",
            Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal(displayName, saved?.SelectedResource);
        Assert.Equal("shell-gdkfxyqe", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.Equal(displayName, cut.FindComponent<TerminalView>().Instance.WindowResourceName);
        Assert.Equal(displayName, cut.Find(".terminal-title").TextContent);
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.Equal("http://localhost/terminal-window/resource/shell%20%231%2F%3F%25%2B?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.Equal($"resource:{displayName}", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("shell-gdkfxyqe")]
    public void SavedSingleton_RestoresDisplayNameOrLegacyInstanceId(string storedResource)
    {
        var storage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
                ? (true, new Terminals.TerminalsPageState(storedResource)) : (false, null)
        };
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell-gdkfxyqe", displayName: "shell")), storage);
        var cut = RenderPage(null);

        Assert.Equal("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        // bUnit does not run the Router when restoring the saved route.
        cut.Render(builder => builder.Add(p => p.ResourceName, "shell"));
        Assert.Equal("shell-gdkfxyqe", cut.Instance.PageViewModel.SelectedResource!.Id!.InstanceId);
        Assert.Equal("shell", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
    }

    [Fact]
    public async Task SingletonSharingDisplayNameWithNonTerminal_UsesInstanceIdLikeConsoleLogs()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("shell-terminal", displayName: "shell"),
            ModelTestHelpers.CreateResource("shell-other", displayName: "shell")));
        var cut = RenderPage("shell-terminal");

        Assert.Equal("http://localhost/terminals/resource/shell-terminal", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("shell-terminal", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.Equal("http://localhost/terminal-window/resource/shell-terminal?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.Equal("resource:shell-terminal", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Selector_OnlyTerminalResourcesAndIndividualReplicas(bool isDesktop)
    {
        var client = CreateClient(
            ModelTestHelpers.CreateResource("ordinary"),
            TerminalSetupHelpers.CreateTerminalResource("shell-1", displayName: "shell", replicaCount: 2),
            TerminalSetupHelpers.CreateTerminalResource("shell-2", displayName: "shell", replicaIndex: 1, replicaCount: 2, state: KnownResourceState.Waiting),
            TerminalSetupHelpers.CreateTerminalResource("hidden", hidden: true));
        TerminalsSetupHelpers.SetupPage(this, client);
        var dialogProvider = Render<CascadingValue<ViewportInformation>>(builder => builder
            .Add(p => p.Value, new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false))
            .AddChildContent<FluentDialogProvider>());
        var cut = RenderPage("shell-2", isDesktop);
        if (!isDesktop)
        {
            cut.Find(".mobile-toolbar").Click();
            dialogProvider.WaitForAssertion(() => Assert.Single(dialogProvider.FindComponents<ResourceSelect>()));
        }
        var selector = isDesktop ? cut.FindComponent<ResourceSelect>().Instance : dialogProvider.FindComponent<ResourceSelect>().Instance;
        Assert.False(selector.CanSelectGrouping);
        Assert.Equal(new string?[] { null, null, "shell-1", "shell-2" }, selector.Resources!.Select(r => r.Id?.InstanceId));
        Assert.Equal(Resources.ControlsStrings.LabelNone, selector.Resources!.First().Name);
        Assert.All(selector.Resources!.Skip(1), r => Assert.NotNull(r.Id));
        var terminal = cut.FindComponent<TerminalView>().Instance;
        Assert.Equal("shell-2", terminal.ResourceName);
        Assert.Equal("shell-2", terminal.WindowResourceName);
        Assert.Equal("shell-2", cut.Find(".terminal-title").TextContent);
        Assert.True(terminal.ShowOpenInWindow);
        Assert.NotNull(terminal.ResourceIcon);
        Assert.Equal("http://localhost/terminals/resource/shell-2", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("shell-2", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
        await cut.InvokeAsync(() => terminal.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.Equal("http://localhost/terminal-window/resource/shell-2?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.Equal("resource:shell-2", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
        Assert.Empty(cut.FindComponents<LogViewer>());
    }

    [Fact]
    public void TerminalWithoutReplicaMetadata_RemainsSelectableAndConnectsByInstanceName()
    {
        var terminal = TerminalSetupHelpers.CreateTerminalResource("shell-instance", displayName: "shell");
        var resource = ModelTestHelpers.CreateResource("shell-instance", displayName: "shell",
            properties: terminal.Properties.Where(p => p.Key == KnownProperties.Terminal.Enabled).ToDictionary());
        TerminalsSetupHelpers.SetupPage(this, CreateClient(resource));
        var cut = RenderPage("shell");

        Assert.Equal("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("shell-instance", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.Equal(new string?[] { null, "shell-instance" },
            cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Id?.InstanceId));
        TerminalSetupHelpers.AssertSingleTerminalConnection(this, "ws://localhost/api/terminal?resource=shell-instance");
    }

    [Theory]
    [InlineData(KnownResourceState.Waiting)]
    [InlineData(KnownResourceState.Starting)]
    [InlineData(KnownResourceState.Finished)]
    public void TerminalResources_NotRunning_RemainSelectable(KnownResourceState state)
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell", state: state)));
        var cut = RenderPage("shell");
        Assert.Equal("shell", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.Equal(new[] { Resources.ControlsStrings.LabelNone, $"shell ({state})" },
            cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Name));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void BaseRoute_DefaultsToNoneAndPromptsForResource(bool isDesktop, bool singleResource)
    {
        var resources = singleResource
            ? new[] { TerminalSetupHelpers.CreateTerminalResource("shell") }
            : new[] { TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last") };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(resources));
        var dialogProvider = Render<CascadingValue<ViewportInformation>>(builder => builder
            .Add(p => p.Value, new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false))
            .AddChildContent<FluentDialogProvider>());
        var cut = RenderPage(null, isDesktop);

        Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.Null(cut.Instance.PageViewModel.SelectedResource.Id);
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Equal(Resources.TerminalStrings.TerminalsSelectAResource, cut.Find(".aspire-empty-content").TextContent.Trim());
        Assert.Equal("WindowConsole", cut.FindComponent<FluentIcon<Icons.Regular.Size20.WindowConsole>>().Instance.Value.Name);
        if (!isDesktop)
        {
            cut.Find(".aspire-empty-content a").Click();
            dialogProvider.WaitForAssertion(() => Assert.Equal(Resources.ControlsStrings.LabelNone,
                dialogProvider.FindComponent<ResourceSelect>().Instance.SelectedResource!.Name));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OptionsMenu_OpensAnchoredToToolbarButton(bool isDesktop)
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("shell"),
            TerminalSetupHelpers.CreateTerminalResource("hidden", hidden: true)));
        var dialogProvider = Render<CascadingValue<ViewportInformation>>(builder => builder
            .Add(p => p.Value, new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false))
            .AddChildContent<FluentDialogProvider>());
        var cut = RenderPage("shell", isDesktop);
        if (!isDesktop)
        {
            cut.Find(".mobile-toolbar").Click();
            dialogProvider.WaitForAssertion(() => Assert.Single(dialogProvider.FindComponents<ResourceSelect>()));
        }
        var buttons = isDesktop ? cut.FindComponents<AspireMenuButton>() : dialogProvider.FindComponents<AspireMenuButton>();
        var options = buttons.Single(b => b.Instance.Title == Resources.TerminalStrings.TerminalsSettings);
        Assert.Empty(options.FindComponents<AspireMenu>());

        options.Find($"#{options.Instance.MenuButtonId}").Click();

        var menu = options.FindComponent<AspireMenu>().Instance;
        Assert.True(menu.Open);
        Assert.True(menu.Anchored);
        Assert.Equal(options.Instance.MenuButtonId, menu.Anchor);
        Assert.Equal(Resources.ControlsStrings.ShowHiddenResources, Assert.Single(menu.Items).Text);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("last", "last")]
    [InlineData("deleted", null)]
    public void BaseRoute_RestoresSelectionOrDefaultsToNone(string? storedResource, string? expected)
    {
        var storage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState && storedResource is not null
                ? (true, new Terminals.TerminalsPageState(storedResource)) : (false, null)
        };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last")), storage);
        var cut = RenderPage(null);
        Assert.Equal($"http://localhost{DashboardUrls.TerminalsUrl(expected)}", Services.GetRequiredService<NavigationManager>().Uri);
        if (expected is not null)
        {
            // bUnit does not run the Router when NavigateTo changes the address.
            cut.Render(builder => builder.Add(p => p.ResourceName, expected));
            Assert.Equal(expected, cut.FindComponent<TerminalView>().Instance.ResourceName);
        }
        else
        {
            Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.Empty(cut.FindComponents<TerminalView>());
        }
    }

    [Fact]
    public void ExplicitRoute_TakesPrecedenceOverSavedSelection()
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
                ? (true, new Terminals.TerminalsPageState("first")) : (false, null),
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last")), storage);
        Assert.Equal("last", RenderPage("last").FindComponent<TerminalView>().Instance.ResourceName);
        Assert.Equal("last", saved?.SelectedResource);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void UnavailablePage_RedirectsToRoot(bool enabled, bool readOnly, bool hasTerminal)
    {
        var client = new TestDashboardClient(isEnabled: enabled, isReadOnly: readOnly,
            initialResources: hasTerminal ? [TerminalSetupHelpers.CreateTerminalResource("shell")] : [],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        Assert.Equal("http://localhost/", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Empty(cut.FindComponents<TerminalView>());
    }

    [Fact]
    public async Task HiddenOnlyResources_StayAvailableAndCanBeRevealed()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("hidden", hidden: true)));
        var cut = RenderPage(null);
        Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal(Resources.ControlsStrings.LabelNone, Assert.Single(cut.FindComponent<ResourceSelect>().Instance.Resources!).Name);
        Assert.Equal(Resources.TerminalStrings.TerminalsSelectAResource, cut.Find(".aspire-empty-content").TextContent.Trim());
        var options = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == Resources.TerminalStrings.TerminalsSettings);
        var showHidden = Assert.Single(options.Instance.ItemsProvider(), i => i.Text == Resources.ControlsStrings.ShowHiddenResources);
        await cut.InvokeAsync(showHidden.OnClick!);
        var selector = cut.FindComponent<ResourceSelect>();
        Assert.Equal(new string?[] { null, "hidden" }, selector.Instance.Resources!.Select(r => r.Id?.InstanceId));
        Assert.Equal(Resources.ControlsStrings.LabelNone, selector.Instance.SelectedResource!.Name);
        Assert.Empty(cut.FindComponents<TerminalView>());
        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));
        Assert.Equal("hidden", cut.FindComponent<TerminalView>().Instance.ResourceName);
    }

    [Fact]
    public async Task ResourceUpdates_PreserveViewerThenFallbackAndRedirect()
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var first = TerminalSetupHelpers.CreateTerminalResource("first");
        var last = TerminalSetupHelpers.CreateTerminalResource("last");
        var client = new TestDashboardClient(isEnabled: true, initialResources: [first, last], resourceChannelProvider: () => updates);
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("last");
        var viewer = cut.FindComponent<TerminalView>().Instance;
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
            TerminalSetupHelpers.CreateTerminalResource("last", state: KnownResourceState.Finished))]);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("last (Finished)", cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.Same(viewer, cut.FindComponent<TerminalView>().Instance);
        });
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Delete, last)]);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.Empty(cut.FindComponents<TerminalView>());
            Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        });
        var navigation = Services.GetRequiredService<NavigationManager>();
        var redirected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LocationChangedEventArgs> onRedirect = (_, args) => redirected.TrySetResult(args.Location);
        navigation.LocationChanged += onRedirect;
        try
        {
            // Redirecting returns without rendering, so a render-driven wait can miss the navigation.
            await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("first"))]);
            Assert.Equal("http://localhost/", await redirected.Task.WaitAsync(DefaultWaitTimeout));
            Assert.Equal("http://localhost/", navigation.Uri);
        }
        finally
        {
            navigation.LocationChanged -= onRedirect;
        }
    }

    [Fact]
    public async Task SelectingResource_PersistsAndReconnectsExistingViewer()
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last")), storage);
        var cut = RenderPage("first");
        var viewer = cut.FindComponent<TerminalView>().Instance;
        var selector = cut.FindComponent<ResourceSelect>();
        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));
        Assert.Equal("last", saved?.SelectedResource);
        Assert.Same(viewer, cut.FindComponent<TerminalView>().Instance);
        Assert.Equal("last", viewer.ResourceName);
        Assert.Single(JSInterop.Invocations, i => i.Identifier == "reconnectTerminal");
    }

    [Fact]
    public async Task SelectingNone_PersistsAndUnmountsViewerWithoutClosingProducer()
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        var client = CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell"));
        TerminalsSetupHelpers.SetupPage(this, client, storage);
        var cut = RenderPage("shell");
        var selector = cut.FindComponent<ResourceSelect>();

        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.First()));

        Assert.NotNull(saved);
        Assert.Null(saved.SelectedResource);
        Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.Empty(cut.FindComponents<TerminalView>());
        Assert.Empty(client.ClosedTerminals);
    }

    [Fact]
    public async Task ResourceUpdates_PreserveNoneSelection()
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")], resourceChannelProvider: () => updates);
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage(null);

        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, TerminalSetupHelpers.CreateTerminalResource("added"))]);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(new string?[] { null, "added", "shell" },
                cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Id?.InstanceId));
            Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.Empty(cut.FindComponents<TerminalView>());
            Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        });
    }

    [Fact]
    public void InvalidResourceRoute_DefaultsToNone()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var cut = RenderPage("deleted");

        Assert.Equal("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.Empty(cut.FindComponents<TerminalView>());
    }

    [Theory]
    [InlineData("", "shell", "shell", 0)]
    [InlineData("/aspire/nested", "shell", "shell", 0)]
    [InlineData("", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B", 2)]
    public async Task OpenWindow_CarriesFontAndKeepsInlineViewer(string pathBase, string name, string escapedName, int replicaIndex)
    {
        Services.AddSingleton<NavigationManager>(new TestNavigationManager($"http://localhost{pathBase}/"));
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource(name, replicaIndex, replicaIndex + 1)), pathBase: pathBase);
        var cut = RenderPage(name);
        var viewer = cut.FindComponent<TerminalView>().Instance;
        await cut.InvokeAsync(() => viewer.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        var open = cut.Find(".terminal-titlebar .terminal-open-window");
        Assert.Equal($"http://localhost{pathBase}/terminal-window/resource/{escapedName}?fontSize=17",
            open.GetAttribute("data-terminal-window-url"));
        Assert.Equal(Resources.TerminalStrings.TerminalToolbarOpenInWindow, open.GetAttribute("aria-label"));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync($"resource:{name}", "opened"));
        Assert.Same(viewer, cut.FindComponent<TerminalView>().Instance);
    }

    [Fact]
    public async Task ResourceActions_ViewDetailsNavigatesToResourceOverview()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var cut = RenderPage("shell");
        var actions = cut.FindComponents<AspireMenuButton>()
            .Single(button => button.Instance.Title == Resources.ControlsStrings.ResourceActions).Instance;
        var viewDetails = Assert.Single(actions.ItemsProvider!(),
            item => item.Text == Resources.ControlsStrings.ActionViewDetailsText);

        await cut.InvokeAsync(viewDetails.OnClick!);

        Assert.Equal("http://localhost/resources/shell", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task Disposal_CancelsResourceWatchWithoutClosingProducer()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell"));
        client.OnResourceSubscriptionDisposed = () => disposed.TrySetResult();
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        await disposed.Task.WaitAsync(DefaultWaitTimeout);
        Assert.Empty(client.ClosedTerminals);
    }

    private static TestDashboardClient CreateClient(params ResourceViewModel[] resources)
        => new(isEnabled: true, initialResources: resources,
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());

    private static string GetStatusText(IRenderedComponent<ResourcesLayout> cut)
        => cut.Find(".resource-terminal-page [role='status']").TextContent.Trim();

    private IRenderedComponent<Terminals> RenderPage(string? resourceName, bool isDesktop = true)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(new Uri(new Uri(navigation.BaseUri), DashboardUrls.TerminalsUrl(resourceName).TrimStart('/')).AbsoluteUri);
        return Render<Terminals>(builder => builder.Add(p => p.ResourceName, resourceName).Add(p => p.ViewportInformation, viewport));
    }
}
