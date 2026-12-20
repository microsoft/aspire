// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Bunit;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Layout;

public partial class TerminalDockTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirstOpening_DefersRenderingButPreservesRemoteActivation(bool remoteActivation)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var processed = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = new TestDashboardClient(
            isEnabled: true,
            terminalChannelProvider: () => updates)
        {
            OnTerminalUpdateProcessed = update => processed.Writer.TryWrite(update)
        };
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        var renderCount = cut.RenderCount;
        WatchTerminalsUpdate[] metadata =
        [
            TerminalSetupHelpers.Snapshot("first", "removed"),
            TerminalSetupHelpers.Change(TerminalChangeType.Retitled, "first", "Renamed"),
            TerminalSetupHelpers.Change(TerminalChangeType.Removed, "removed"),
            TerminalSetupHelpers.Change(TerminalChangeType.Added, "second")
        ];

        foreach (var update in metadata)
        {
            await updates.Writer.WriteAsync(update);
            Assert.AreSame(update, await processed.Reader.ReadAsync().AsTask().DefaultTimeout());
            Assert.AreEqual(renderCount, cut.RenderCount);
        }
        Assert.AreEqual(1, client.TerminalSubscriptionCount);
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
        Assert.IsEmpty(cut.FindAll(".terminal-dock"));
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(IsTerminalModuleImport));

        if (remoteActivation)
        {
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "first", "Renamed"));
            await processed.Reader.ReadAsync().AsTask().DefaultTimeout();
        }
        else
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
        }
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll(".terminal-dock.visible"));
            Assert.AreSequenceEqual(["Renamed", "second"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
            Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count);
        });

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot());
        await processed.Reader.ReadAsync().AsTask().DefaultTimeout();
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock-panel")));
        Assert.AreEqual(0, client.ResourceSubscriptionCount);

        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        Assert.AreEqual(1, client.TerminalSubscriptionCount);
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        Assert.AreEqual(0, client.ActiveTerminalSubscriptionCount);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task DisabledOrReadOnly_DoesNotWatchOrInitialize(bool enabled, bool readOnly)
    {
        var client = new TestDashboardClient(isEnabled: enabled, isReadOnly: readOnly);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();

        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();

        Assert.AreEqual(0, client.TerminalSubscriptionCount);
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
        Assert.IsEmpty(cut.FindAll(".terminal-dock"));
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(IsTerminalModuleImport));
    }

    [TestMethod]
    [DataRow("import")]
    [DataRow("registerResizeHandle")]
    [DataRow("registerTabNavigation")]
    public async Task Initialization_OverlappingRendersRegisterListenersOnce(string delayedStage)
    {
        TerminalSetupHelpers.SetupTerminalComponents(this, TerminalSetupHelpers.CreateTerminalDashboardClient());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier =>
            {
                if (identifier == delayedStage)
                {
                    started.TrySetResult();
                    return release.Task;
                }
                return Task.CompletedTask;
            }
        };
        var import = TestJSObjectReference.SetupImport(this, "./Components/Layout/TerminalDock.razor.js");
        if (delayedStage != "import")
        {
            import.SetResult(module);
        }
        var cut = Render<TerminalDock>();
        try
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            if (delayedStage != "import")
            {
                await started.Task.DefaultTimeout();
            }
            cut.Render();
            await cut.InvokeAsync(() => cut.Instance.SetHeightAsync(450, 800));
            Assert.ContainsSingle(import.Invocations);
            Assert.AreSequenceEqual(delayedStage switch
            {
                "import" => [],
                "registerResizeHandle" => new[] { "registerResizeHandle" },
                _ => new[] { "registerResizeHandle", "registerTabNavigation" }
            }, module.Invocations.Select(invocation => invocation.Identifier));
        }
        finally
        {
            if (delayedStage == "import")
            {
                import.SetResult(module);
            }
            release.TrySetResult();
        }

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => Task.FromResult(module.Invocations.Any(invocation => invocation.Identifier == "registerTabNavigation")),
            "Dock initialization did not complete.");
        var reference = Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalDock>>(module.Invocations.First().Arguments[1]);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();

        Assert.AreSequenceEqual(["registerResizeHandle", "registerTabNavigation", "unregisterResizeHandle", "unregisterTabNavigation"],
            module.Invocations.Select(invocation => invocation.Identifier));
        Assert.AreEqual(1, module.DisposeCount);
        Assert.ThrowsExactly<ObjectDisposedException>(() => reference.Value);
    }

    [TestMethod]
    [DataRow("import")]
    [DataRow("registerResizeHandle")]
    [DataRow("registerTabNavigation")]
    public async Task Disposal_DuringInitialization_JoinsAndReleasesPartialRegistration(string delayedStage)
    {
        TerminalSetupHelpers.SetupTerminalComponents(this, TerminalSetupHelpers.CreateTerminalDashboardClient());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier =>
            {
                if (identifier == delayedStage)
                {
                    started.TrySetResult();
                    return release.Task;
                }
                return Task.CompletedTask;
            }
        };
        var import = TestJSObjectReference.SetupImport(this, "./Components/Layout/TerminalDock.razor.js");
        if (delayedStage != "import")
        {
            import.SetResult(module);
        }
        var cut = Render<TerminalDock>();
        Task disposing = Task.CompletedTask;
        try
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            if (delayedStage != "import")
            {
                await started.Task.DefaultTimeout();
            }
            await cut.InvokeAsync(() => { disposing = cut.Instance.DisposeAsync().AsTask(); });
            Assert.IsFalse(disposing.IsCompleted);
            await cut.InvokeAsync(() => Assert.AreSame(disposing, cut.Instance.DisposeAsync().AsTask()));
            Assert.AreEqual(0, module.DisposeCount);
        }
        finally
        {
            if (delayedStage == "import")
            {
                import.SetResult(module);
            }
            release.TrySetResult();
            await disposing.DefaultTimeout();
        }

        Assert.AreSequenceEqual(delayedStage switch
        {
            "import" => [],
            "registerResizeHandle" => new[] { "registerResizeHandle", "unregisterResizeHandle" },
            _ => new[] { "registerResizeHandle", "registerTabNavigation", "unregisterResizeHandle", "unregisterTabNavigation" }
        }, module.Invocations.Select(invocation => invocation.Identifier));
        Assert.AreEqual(1, module.DisposeCount);
        if (delayedStage != "import")
        {
            var reference = Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalDock>>(module.Invocations.First().Arguments[1]);
            Assert.ThrowsExactly<ObjectDisposedException>(() => reference.Value);
        }
    }

    [TestMethod]
    [DataRow("import")]
    [DataRow("registerResizeHandle")]
    [DataRow("registerTabNavigation")]
    public async Task InitializationFailure_PropagatesAndDisposalReleasesPartialState(string failedStage)
    {
        TerminalSetupHelpers.SetupTerminalComponents(this, TerminalSetupHelpers.CreateTerminalDashboardClient());
        var failure = new JSException("Dock initialization failed.");
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier => identifier == failedStage ? Task.FromException(failure) : Task.CompletedTask
        };
        var import = TestJSObjectReference.SetupImport(this, "./Components/Layout/TerminalDock.razor.js");
        var cut = Render<TerminalDock>();
        var component = cut.Instance;
        await cut.InvokeAsync(component.ToggleAsync);
        if (failedStage == "import")
        {
            import.SetException(failure);
        }
        else
        {
            import.SetResult(module);
        }

        Assert.AreSame(failure, await Renderer.UnhandledException.DefaultTimeout());
        await DisposeOnRendererDispatcherAsync(() => component.DisposeAsync().AsTask()).DefaultTimeout();

        Assert.AreSequenceEqual(failedStage switch
        {
            "import" => [],
            "registerResizeHandle" => new[] { "registerResizeHandle", "unregisterResizeHandle" },
            _ => new[] { "registerResizeHandle", "registerTabNavigation", "unregisterResizeHandle", "unregisterTabNavigation" }
        }, module.Invocations.Select(invocation => invocation.Identifier));
        Assert.AreEqual(failedStage == "import" ? 0 : 1, module.DisposeCount);
        if (failedStage != "import")
        {
            var reference = Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalDock>>(module.Invocations.First().Arguments[1]);
            Assert.ThrowsExactly<ObjectDisposedException>(() => reference.Value);
        }
    }

    private static bool IsTerminalModuleImport(JSRuntimeInvocation invocation)
        => invocation.Identifier == "import" && invocation.Arguments[0] is string path &&
            (path.EndsWith("/TerminalDock.razor.js", StringComparison.Ordinal) ||
             path.EndsWith("/TerminalView.razor.js", StringComparison.Ordinal) ||
             path.EndsWith("/app-terminalwindow.js", StringComparison.Ordinal));
}
