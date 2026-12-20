// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class TerminalDisconnectedBannerTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("0", "Terminal disconnected (exit code 0). The last output has been preserved.", "Terminal disconnected (exit code 0). Show recovery actions")]
    [DataRow("42", "Terminal disconnected (exit code 42). The last output has been preserved.", "Terminal disconnected (exit code 42). Show recovery actions")]
    [DataRow("-1", "Terminal disconnected (exit code -1). The last output has been preserved.", "Terminal disconnected (exit code -1). Show recovery actions")]
    [DataRow(null, "Terminal disconnected. The last output has been preserved.", "Terminal disconnected. Show recovery actions")]
    public async Task Message_TracksReportedExitCodeAndClearsWhenResourceIsRemoved(string? exitCode, string message, string label)
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var initial = ModelTestHelpers.CreateResource(resourceName: "shell");
        var client = new TestDashboardClient(isEnabled: true, initialResources: [initial], resourceChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDisconnectedBanner>(builder => builder.Add(p => p.ResourceName, "shell"));
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.ResourceSubscriptionCount));
        Assert.AreEqual("Terminal disconnected. The last output has been preserved.", cut.Find("[role=status]").TextContent);

        var resource = ModelTestHelpers.CreateResource(resourceName: "shell", state: KnownResourceState.Finished, properties: exitCode is null ? [] : new()
        {
            [KnownProperties.Resource.ExitCode] = new(KnownProperties.Resource.ExitCode, Value.ForString(exitCode),
                isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false)
        });
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, resource)]);
        cut.WaitForAssertion(() => Assert.AreEqual(message, cut.Find("[role=status]").TextContent));
        await cut.Find(".terminal-show-output").ClickAsync(new());
        Assert.AreEqual(label, cut.Find(".terminal-show-banner").GetAttribute("aria-label"));
        Assert.AreEqual(label, cut.Find(".terminal-show-banner").GetAttribute("title"));

        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Delete, resource)]);
        cut.WaitForAssertion(() => Assert.AreEqual("Terminal disconnected. Show recovery actions", cut.Find(".terminal-show-banner").GetAttribute("aria-label")));
        await cut.Find(".terminal-show-banner").ClickAsync(new());
        Assert.AreEqual("Terminal disconnected. The last output has been preserved.", cut.Find("[role=status]").TextContent);
    }

    [TestMethod]
    [DataRow(CommandViewModel.StartCommand, ResourceCommandResponseKind.Succeeded)]
    [DataRow(CommandViewModel.RestartCommand, ResourceCommandResponseKind.Succeeded)]
    [DataRow(CommandViewModel.StartCommand, ResourceCommandResponseKind.Failed)]
    [DataRow(CommandViewModel.RestartCommand, ResourceCommandResponseKind.Cancelled)]
    public async Task Restart_ExecutesAdvertisedCommandForExactReplicaAndReportsResult(string commandName, ResourceCommandResponseKind resultKind)
    {
        var executions = new ConcurrentQueue<(string Resource, string Command)>();
        var response = new TaskCompletionSource<ResourceCommandResponseViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = ModelTestHelpers.CreateResource(resourceName: "shell-replica",
            displayName: "shell", commands: [CreateCommand(commandName)]);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>(),
            executeResourceCommand: (name, _, command, _, _) =>
            {
                executions.Enqueue((name, command.Name));
                return response.Task;
            });
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        Render<FluentToastProvider>();
        var restarted = 0;
        var cut = Render<TerminalDisconnectedBanner>(builder => builder
            .Add(p => p.ResourceName, "shell-replica")
            .Add(p => p.OnRestarted, () => restarted++));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-restart-resource")));
        Assert.AreEqual("Restart resource", cut.Find(".terminal-restart-resource").TextContent.Trim());
        Assert.AreEqual("Terminal disconnected. The last output has been preserved.", cut.Find("[role=status]").TextContent);

        var click = cut.InvokeAsync(() => cut.Find(".terminal-restart-resource").ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual([("shell-replica", commandName)], executions.ToArray()));
        Assert.IsTrue(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-restart-resource").Instance.Disabled);
        response.SetResult(new ResourceCommandResponseViewModel { Kind = resultKind, Message = "Command result" });
        await click;
        Assert.IsFalse(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-restart-resource").Instance.Disabled);
        var notification = Assert.ContainsSingle(Services.GetRequiredService<Dashboard.Model.INotificationService>().GetNotifications()).Entry;
        Assert.AreEqual(resultKind switch
        {
            ResourceCommandResponseKind.Succeeded => MessageBarIntent.Success,
            ResourceCommandResponseKind.Cancelled => MessageBarIntent.Info,
            _ => MessageBarIntent.Error
        },
            notification.Intent);
        Assert.AreEqual(resultKind == ResourceCommandResponseKind.Succeeded ? 1 : 0, restarted);
        Assert.ContainsSingle(cut.FindAll("[role=status]"));
    }

    [TestMethod]
    public async Task Restart_UsesCapturedResourceNameWhileResourcesChange()
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var response = new TaskCompletionSource<ResourceCommandResponseViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = ModelTestHelpers.CreateResource(resourceName: "shell-replica",
            displayName: "shell", commands: [CreateCommand(CommandViewModel.RestartCommand)]);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource],
            resourceChannelProvider: () => updates, executeResourceCommand: (_, _, _, _, _) => response.Task);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalDisconnectedBanner>(builder => builder.Add(p => p.ResourceName, "shell-replica"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-restart-resource")));

        var click = cut.InvokeAsync(() => cut.Find(".terminal-restart-resource").ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindComponents<FluentButton>()
            .Single(b => b.Instance.Class == "terminal-restart-resource").Instance.Disabled));
        var updated = ModelTestHelpers.CreateResource(resourceName: "shell-replica", displayName: "shell",
            commands: [CreateCommand(CommandViewModel.RestartCommand)], state: KnownResourceState.Finished, properties: new()
            {
                [KnownProperties.Resource.ExitCode] = new(KnownProperties.Resource.ExitCode, Value.ForString("42"),
                    isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false)
            });
        await updates.Writer.WriteAsync([
            new(ResourceViewModelChangeType.Upsert, updated),
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource(resourceName: "shell-other", displayName: "shell"))]);
        cut.WaitForAssertion(() => Assert.AreEqual("Terminal disconnected (exit code 42). The last output has been preserved.",
            cut.Find("[role=status]").TextContent));
        response.SetResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
        await click;

        // MainLayout rerenders the provider when a command replaces its notification.
        toasts.Render();
        toasts.WaitForAssertion(() => Assert.AreEqual($"shell \"{CommandViewModel.RestartCommand}\" succeeded",
            toasts.FindComponent<FluentToast>().Instance.Title));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void Restart_ReadOnlyViewsDoNotOfferResourceMutation(bool readOnly, bool clientReadOnly)
    {
        var resource = ModelTestHelpers.CreateResource(resourceName: "shell",
            commands: [CreateCommand(CommandViewModel.RestartCommand)]);
        var client = new TestDashboardClient(isEnabled: true, isReadOnly: clientReadOnly, initialResources: [resource],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDisconnectedBanner>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.ReadOnly, readOnly));
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.ResourceSubscriptionCount));
        Assert.AreEqual(readOnly || clientReadOnly ? 0 : 1, cut.FindAll(".terminal-restart-resource").Count);
    }

    [TestMethod]
    public async Task Restart_TracksCommandAvailabilityAndResourceRemoval()
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var resource = ModelTestHelpers.CreateResource(resourceName: "shell", commands:
            [CreateCommand(CommandViewModel.RestartCommand, CommandViewModelState.Hidden)]);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource], resourceChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDisconnectedBanner>(builder => builder.Add(p => p.ResourceName, "shell"));
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.ResourceSubscriptionCount));
        Assert.IsEmpty(cut.FindAll(".terminal-restart-resource"));

        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource(resourceName: "shell",
            commands: [CreateCommand(CommandViewModel.RestartCommand, CommandViewModelState.Disabled)]))]);
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-restart-resource").Instance.Disabled));

        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource(resourceName: "shell",
            commands: [CreateCommand(CommandViewModel.RestartCommand, CommandViewModelState.Disabled),
                CreateCommand(CommandViewModel.StartCommand)]))]);
        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-restart-resource").Instance.Disabled));

        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Delete, resource)]);
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".terminal-restart-resource")));
        Assert.ContainsSingle(cut.FindAll("[role=status]"));
    }

    [TestMethod]
    public async Task Close_InvokesOwningSurfaceWithoutSubscribingToResources()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCount = 0;
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient();
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDisconnectedBanner>(builder => builder.Add(p => p.OnClose,
            EventCallback.Factory.Create(this, () =>
            {
                closeCount++;
                return completion.Task;
            })));
        Assert.AreEqual("Close tab", cut.Find(".terminal-close-tab").TextContent.Trim());
        var click = cut.InvokeAsync(() => cut.Find(".terminal-close-tab").ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.AreEqual(1, closeCount));
        Assert.IsTrue(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-close-tab").Instance.Disabled);
        completion.SetResult();
        await click;
        Assert.IsFalse(cut.FindComponents<FluentButton>().Single(b => b.Instance.Class == "terminal-close-tab").Instance.Disabled);
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
    }

    private static CommandViewModel CreateCommand(string name, CommandViewModelState state = CommandViewModelState.Enabled) =>
        new(name, state, name, string.Empty, string.Empty, [], false, "ArrowClockwise", IconVariant.Regular);
}
