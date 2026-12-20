// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public class TerminalsTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ModernLayout_RendersFullTerminalForTheRouteSelection(bool isDesktop)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first-instance", displayName: "first", autoFit: true),
            TerminalSetupHelpers.CreateTerminalResource("second", autoFit: false));
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, client);
        var storage = Assert.IsExactInstanceOfType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        storage.OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
            ? (true, new Terminals.TerminalsPageState("second")) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        string? resourceName = "first";
        navigation.NavigateTo(DashboardUrls.TerminalsUrl(resourceName) + "?pane=tags#output");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.AddAttribute(1, nameof(Terminals.ResourceName), resourceName);
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("http://localhost/terminals/resource/first?pane=tags#output", navigation.Uri);
            Assert.AreEqual(ResourceTab.Terminal, cut.Instance.CurrentTab);
            var viewer = cut.FindComponent<TerminalView>().Instance;
            Assert.AreEqual("first-instance", viewer.ResourceName);
            Assert.IsFalse(viewer.Chromeless);
            Assert.IsFalse(viewer.Embedded);
            Assert.IsTrue(viewer.ShowDimensionsPicker);
            Assert.IsTrue(viewer.ShowOpenInWindow);
            Assert.IsTrue(viewer.AutoFit);
        });
        Assert.IsEmpty(cut.FindComponents<ResourceSelect>());

        resourceName = "second";
        navigation.NavigateTo(DashboardUrls.TerminalsUrl(resourceName));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("http://localhost/terminals/resource/second", navigation.Uri);
            Assert.AreSequenceEqual(["second"], cut.Instance.SelectedResourceNames);
            var viewer = cut.FindComponent<TerminalView>().Instance;
            Assert.AreEqual("second", viewer.ResourceName);
            Assert.IsFalse(viewer.AutoFit);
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
        Assert.AreEqual("http://localhost/resources/second", navigation.Uri);
        storage.OnSetAsync = null;

        // The layout can update the outgoing page's cascading parameters before the router replaces its body.
        cut.Render();
        Assert.AreEqual("http://localhost/resources/second", navigation.Uri);

        await cut.InvokeAsync(() => cut.FindComponent<Terminals>().Instance.DisposeAsync().AsTask());
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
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
            Assert.AreEqual("hidden-instance", cut.FindComponent<TerminalView>().Instance.ResourceName);
            Assert.AreEqual(navigation.ToAbsoluteUri(url).AbsoluteUri, navigation.Uri);
            Assert.AreSequenceEqual(["visible"], cut.Instance.GetPaneRows().Select(r => r.Resource.Name));
        });
    }

    [TestMethod]
    public void ModernLayout_DoesNotRestoreSavedTerminalWhenNoResourceIsSelected()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        TerminalsSetupHelpers.SetupResourcesPage(this, viewport, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var storage = Assert.IsExactInstanceOfType<TestSessionStorage>(Services.GetRequiredService<ISessionStorage>());
        storage.OnGetAsync = key => key == BrowserStorageKeys.TerminalsPageState
            ? (true, new Terminals.TerminalsPageState("shell")) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TerminalsUrl());

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Terminals>(0);
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalsSelectAResource,
            cut.Find(".resource-terminal-page [role='status']").TextContent.Trim()));
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.AreEqual("http://localhost/terminals", navigation.Uri);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public void ResourceSizingPreferenceDeterminesInitialAutoFit(bool? resourceAutoFit, bool expectedAutoFit)
    {
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell", autoFit: resourceAutoFit)));
        var cut = RenderPage("shell");

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(expectedAutoFit, cut.FindComponent<TerminalView>().Instance.AutoFit);
            var initialization = Assert.ContainsSingle(invocation => invocation.Identifier == "initTerminal", JSInterop.Invocations);
            Assert.AreEqual(expectedAutoFit, Assert.IsExactInstanceOfType<TerminalViewOptions>(initialization.Arguments[3]).AutoFit);
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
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

        Assert.IsTrue(client.WhenConnected.IsCompleted);
        Assert.AreEqual(savedSelection ? "http://localhost/terminals" : "http://localhost/terminals/resource/shell", navigation.Uri);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.AreEqual(0, client.ResourceSubscriptionCount);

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
            Assert.AreEqual("shell-instance", viewer.ResourceName);
            Assert.AreEqual("shell", viewer.WindowResourceName);
            Assert.AreEqual("http://localhost/terminals/resource/shell", navigation.Uri);
        });
    }

    [TestMethod]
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

        Assert.AreEqual("http://localhost/terminals/resource/shell", navigation.Uri);
        ready.SetResult();
        await redirected.Task.WaitAsync(DefaultWaitTimeout);
        Assert.AreEqual("http://localhost/", navigation.Uri);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
    }

    [TestMethod]
    [DataRow("storage")]
    [DataRow("resources")]
    [DataRow("subscription")]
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
        Assert.IsFalse(Renderer.UnhandledException.IsCompleted);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.AreEqual("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    public void InitialConnection_DoesNotRedirectBeforeSnapshotLoads()
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(isEnabled: true, whenConnected: connected.Task,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        Assert.AreEqual("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        connected.SetResult();
        cut.WaitForAssertion(() => Assert.AreEqual("shell", cut.FindComponent<TerminalView>().Instance.ResourceName));
    }

    [TestMethod]
    [DataRow("shell", true)]
    [DataRow("shell", false)]
    [DataRow("shell-gdkfxyqe", true)]
    [DataRow("shell-gdkfxyqe", false)]
    public async Task SingletonRoute_UsesDisplayNameLikeConsoleLogs(string resourceName, bool isDesktop)
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsExactInstanceOfType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell-gdkfxyqe", displayName: "shell")), storage);
        var cut = RenderPage(resourceName, isDesktop);

        Assert.AreEqual("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual("shell-gdkfxyqe", cut.Instance.PageViewModel.SelectedResource!.Id!.InstanceId);
        Assert.AreEqual("shell-gdkfxyqe", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.AreEqual("shell", cut.FindComponent<TerminalView>().Instance.WindowResourceName);
        Assert.AreEqual("shell", cut.Find(".terminal-title").TextContent);
        Assert.AreEqual("shell", saved?.SelectedResource);
        Assert.AreEqual("/terminals/resource/shell",
            cut.Instance.GetUrlFromSerializableViewModel(new("shell-gdkfxyqe")));

        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.AreEqual("http://localhost/terminal-window/resource/shell?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual("resource:shell", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [TestMethod]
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
                    saved = Assert.IsExactInstanceOfType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this,
            CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell-gdkfxyqe", displayName: displayName)), storage);
        var cut = RenderPage(null);
        var selector = cut.FindComponent<ResourceSelect>();

        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));

        Assert.AreEqual("http://localhost/terminals/resource/shell%20%231%2F%3F%25%2B",
            Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual(displayName, saved?.SelectedResource);
        Assert.AreEqual("shell-gdkfxyqe", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.AreEqual(displayName, cut.FindComponent<TerminalView>().Instance.WindowResourceName);
        Assert.AreEqual(displayName, cut.Find(".terminal-title").TextContent);
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.AreEqual("http://localhost/terminal-window/resource/shell%20%231%2F%3F%25%2B?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual($"resource:{displayName}", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [TestMethod]
    [DataRow("shell")]
    [DataRow("shell-gdkfxyqe")]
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

        Assert.AreEqual("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        // bUnit does not run the Router when restoring the saved route.
        cut.Render(builder => builder.Add(p => p.ResourceName, "shell"));
        Assert.AreEqual("shell-gdkfxyqe", cut.Instance.PageViewModel.SelectedResource!.Id!.InstanceId);
        Assert.AreEqual("shell", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
    }

    [TestMethod]
    public async Task SingletonSharingDisplayNameWithNonTerminal_UsesInstanceIdLikeConsoleLogs()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("shell-terminal", displayName: "shell"),
            ModelTestHelpers.CreateResource("shell-other", displayName: "shell")));
        var cut = RenderPage("shell-terminal");

        Assert.AreEqual("http://localhost/terminals/resource/shell-terminal", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual("shell-terminal", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.AreEqual("http://localhost/terminal-window/resource/shell-terminal?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual("resource:shell-terminal", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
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
            dialogProvider.WaitForAssertion(() => Assert.ContainsSingle(dialogProvider.FindComponents<ResourceSelect>()));
        }
        var selector = isDesktop ? cut.FindComponent<ResourceSelect>().Instance : dialogProvider.FindComponent<ResourceSelect>().Instance;
        Assert.IsFalse(selector.CanSelectGrouping);
        Assert.AreSequenceEqual(new string?[] { null, null, "shell-1", "shell-2" }, selector.Resources!.Select(r => r.Id?.InstanceId));
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, selector.Resources!.First().Name);
        AssertEx.All(selector.Resources!.Skip(1), r => Assert.IsNotNull(r.Id));
        var terminal = cut.FindComponent<TerminalView>().Instance;
        Assert.AreEqual("shell-2", terminal.ResourceName);
        Assert.AreEqual("shell-2", terminal.WindowResourceName);
        Assert.AreEqual("shell-2", cut.Find(".terminal-title").TextContent);
        Assert.IsTrue(terminal.ShowOpenInWindow);
        Assert.IsNotNull(terminal.ResourceIcon);
        Assert.AreEqual("http://localhost/terminals/resource/shell-2", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual("shell-2", cut.Instance.ConvertViewModelToSerializable().SelectedResource);
        await cut.InvokeAsync(() => terminal.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 17
        }));
        Assert.AreEqual("http://localhost/terminal-window/resource/shell-2?fontSize=17",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual("resource:shell-2", cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
        Assert.IsEmpty(cut.FindComponents<LogViewer>());
    }

    [TestMethod]
    public void TerminalWithoutReplicaMetadata_RemainsSelectableAndConnectsByInstanceName()
    {
        var terminal = TerminalSetupHelpers.CreateTerminalResource("shell-instance", displayName: "shell");
        var resource = ModelTestHelpers.CreateResource("shell-instance", displayName: "shell",
            properties: terminal.Properties.Where(p => p.Key == KnownProperties.Terminal.Enabled).ToDictionary());
        TerminalsSetupHelpers.SetupPage(this, CreateClient(resource));
        var cut = RenderPage("shell");

        Assert.AreEqual("http://localhost/terminals/resource/shell", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual("shell-instance", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.AreSequenceEqual(new string?[] { null, "shell-instance" },
            cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Id?.InstanceId));
        TerminalSetupHelpers.AssertSingleTerminalConnection(this, "ws://localhost/api/terminal?resource=shell-instance");
    }

    [TestMethod]
    [DataRow(KnownResourceState.Waiting)]
    [DataRow(KnownResourceState.Starting)]
    [DataRow(KnownResourceState.Finished)]
    public void TerminalResources_NotRunning_RemainSelectable(KnownResourceState state)
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell", state: state)));
        var cut = RenderPage("shell");
        Assert.AreEqual("shell", cut.FindComponent<TerminalView>().Instance.ResourceName);
        Assert.AreSequenceEqual(new[] { Resources.ControlsStrings.LabelNone, $"shell ({state})" },
            cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Name));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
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

        Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.IsNull(cut.Instance.PageViewModel.SelectedResource.Id);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.AreEqual(Resources.TerminalStrings.TerminalsSelectAResource, cut.Find(".aspire-empty-content").TextContent.Trim());
        Assert.AreEqual("WindowConsole", cut.FindComponent<FluentIcon<Icons.Regular.Size20.WindowConsole>>().Instance.Value.Name);
        if (!isDesktop)
        {
            cut.Find(".aspire-empty-content a").Click();
            dialogProvider.WaitForAssertion(() => Assert.AreEqual(Resources.ControlsStrings.LabelNone,
                dialogProvider.FindComponent<ResourceSelect>().Instance.SelectedResource!.Name));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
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
            dialogProvider.WaitForAssertion(() => Assert.ContainsSingle(dialogProvider.FindComponents<ResourceSelect>()));
        }
        var buttons = isDesktop ? cut.FindComponents<AspireMenuButton>() : dialogProvider.FindComponents<AspireMenuButton>();
        var options = buttons.Single(b => b.Instance.Title == Resources.TerminalStrings.TerminalsSettings);
        Assert.IsEmpty(options.FindComponents<AspireMenu>());

        options.Find($"#{options.Instance.MenuButtonId}").Click();

        var menu = options.FindComponent<AspireMenu>().Instance;
        Assert.IsTrue(menu.Open);
        Assert.IsTrue(menu.Anchored);
        Assert.AreEqual(options.Instance.MenuButtonId, menu.Anchor);
        Assert.AreEqual(Resources.ControlsStrings.ShowHiddenResources, Assert.ContainsSingle(menu.Items).Text);
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("last", "last")]
    [DataRow("deleted", null)]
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
        Assert.AreEqual($"http://localhost{DashboardUrls.TerminalsUrl(expected)}", Services.GetRequiredService<NavigationManager>().Uri);
        if (expected is not null)
        {
            // bUnit does not run the Router when NavigateTo changes the address.
            cut.Render(builder => builder.Add(p => p.ResourceName, expected));
            Assert.AreEqual(expected, cut.FindComponent<TerminalView>().Instance.ResourceName);
        }
        else
        {
            Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
        }
    }

    [TestMethod]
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
                    saved = Assert.IsExactInstanceOfType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last")), storage);
        Assert.AreEqual("last", RenderPage("last").FindComponent<TerminalView>().Instance.ResourceName);
        Assert.AreEqual("last", saved?.SelectedResource);
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    public void UnavailablePage_RedirectsToRoot(bool enabled, bool readOnly, bool hasTerminal)
    {
        var client = new TestDashboardClient(isEnabled: enabled, isReadOnly: readOnly,
            initialResources: hasTerminal ? [TerminalSetupHelpers.CreateTerminalResource("shell")] : [],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        Assert.AreEqual("http://localhost/", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
    }

    [TestMethod]
    public async Task HiddenOnlyResources_StayAvailableAndCanBeRevealed()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("hidden", hidden: true)));
        var cut = RenderPage(null);
        Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, Assert.ContainsSingle(cut.FindComponent<ResourceSelect>().Instance.Resources!).Name);
        Assert.AreEqual(Resources.TerminalStrings.TerminalsSelectAResource, cut.Find(".aspire-empty-content").TextContent.Trim());
        var options = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == Resources.TerminalStrings.TerminalsSettings);
        var showHidden = Assert.ContainsSingle(i => i.Text == Resources.ControlsStrings.ShowHiddenResources, options.Instance.ItemsProvider());
        await cut.InvokeAsync(showHidden.OnClick!);
        var selector = cut.FindComponent<ResourceSelect>();
        Assert.AreSequenceEqual(new string?[] { null, "hidden" }, selector.Instance.Resources!.Select(r => r.Id?.InstanceId));
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, selector.Instance.SelectedResource!.Name);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));
        Assert.AreEqual("hidden", cut.FindComponent<TerminalView>().Instance.ResourceName);
    }

    [TestMethod]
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
            Assert.AreEqual("last (Finished)", cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.AreSame(viewer, cut.FindComponent<TerminalView>().Instance);
        });
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Delete, last)]);
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        });
        var navigation = Services.GetRequiredService<NavigationManager>();
        var redirected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LocationChangedEventArgs> onRedirect = (_, args) => redirected.TrySetResult(args.Location);
        navigation.LocationChanged += onRedirect;
        try
        {
            // Redirecting returns without rendering, so a render-driven wait can miss the navigation.
            await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("first"))]);
            Assert.AreEqual("http://localhost/", await redirected.Task.WaitAsync(DefaultWaitTimeout));
            Assert.AreEqual("http://localhost/", navigation.Uri);
        }
        finally
        {
            navigation.LocationChanged -= onRedirect;
        }
    }

    [TestMethod]
    public async Task SelectingResource_PersistsAndReconnectsExistingViewer()
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsExactInstanceOfType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        TerminalsSetupHelpers.SetupPage(this, CreateClient(
            TerminalSetupHelpers.CreateTerminalResource("first"), TerminalSetupHelpers.CreateTerminalResource("last")), storage);
        var cut = RenderPage("first");
        var viewer = cut.FindComponent<TerminalView>().Instance;
        var selector = cut.FindComponent<ResourceSelect>();
        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.Last()));
        Assert.AreEqual("last", saved?.SelectedResource);
        Assert.AreSame(viewer, cut.FindComponent<TerminalView>().Instance);
        Assert.AreEqual("last", viewer.ResourceName);
        Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", JSInterop.Invocations);
    }

    [TestMethod]
    public async Task SelectingNone_PersistsAndUnmountsViewerWithoutClosingProducer()
    {
        Terminals.TerminalsPageState? saved = null;
        var storage = new TestSessionStorage
        {
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.TerminalsPageState)
                {
                    saved = Assert.IsExactInstanceOfType<Terminals.TerminalsPageState>(value);
                }
            }
        };
        var client = CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell"));
        TerminalsSetupHelpers.SetupPage(this, client, storage);
        var cut = RenderPage("shell");
        var selector = cut.FindComponent<ResourceSelect>();

        await cut.InvokeAsync(() => selector.Instance.SelectedResourceChanged.InvokeAsync(selector.Instance.Resources!.First()));

        Assert.IsNotNull(saved);
        Assert.IsNull(saved.SelectedResource);
        Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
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
            Assert.AreSequenceEqual(new string?[] { null, "added", "shell" },
                cut.FindComponent<ResourceSelect>().Instance.Resources!.Select(r => r.Id?.InstanceId));
            Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        });
    }

    [TestMethod]
    public void InvalidResourceRoute_DefaultsToNone()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var cut = RenderPage("deleted");

        Assert.AreEqual("http://localhost/terminals", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.AreEqual(Resources.ControlsStrings.LabelNone, cut.Instance.PageViewModel.SelectedResource!.Name);
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
    }

    [TestMethod]
    [DataRow("", "shell", "shell", 0)]
    [DataRow("/aspire/nested", "shell", "shell", 0)]
    [DataRow("", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B", 2)]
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
        Assert.AreEqual($"http://localhost{pathBase}/terminal-window/resource/{escapedName}?fontSize=17",
            open.GetAttribute("data-terminal-window-url"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalToolbarOpenInWindow, open.GetAttribute("aria-label"));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync($"resource:{name}", "opened"));
        Assert.AreSame(viewer, cut.FindComponent<TerminalView>().Instance);
    }

    [TestMethod]
    public async Task ResourceActions_ViewDetailsNavigatesToResourceOverview()
    {
        TerminalsSetupHelpers.SetupPage(this, CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell")));
        var cut = RenderPage("shell");
        var actions = cut.FindComponents<AspireMenuButton>()
            .Single(button => button.Instance.Title == Resources.ControlsStrings.ResourceActions).Instance;
        var viewDetails = Assert.ContainsSingle(item => item.Text == Resources.ControlsStrings.ActionViewDetailsText,
            actions.ItemsProvider!());

        await cut.InvokeAsync(viewDetails.OnClick!);

        Assert.AreEqual("http://localhost/resources/shell", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [TestMethod]
    public async Task Disposal_CancelsResourceWatchWithoutClosingProducer()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient(TerminalSetupHelpers.CreateTerminalResource("shell"));
        client.OnResourceSubscriptionDisposed = () => disposed.TrySetResult();
        TerminalsSetupHelpers.SetupPage(this, client);
        var cut = RenderPage("shell");
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        await disposed.Task.WaitAsync(DefaultWaitTimeout);
        Assert.IsEmpty(client.ClosedTerminals);
    }

    private static TestDashboardClient CreateClient(params ResourceViewModel[] resources)
        => new(isEnabled: true, initialResources: resources,
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());

    private IRenderedComponent<Terminals> RenderPage(string? resourceName, bool isDesktop = true)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(new Uri(new Uri(navigation.BaseUri), DashboardUrls.TerminalsUrl(resourceName).TrimStart('/')).AbsoluteUri);
        return Render<Terminals>(builder => builder.Add(p => p.ResourceName, resourceName).Add(p => p.ViewportInformation, viewport));
    }
}
