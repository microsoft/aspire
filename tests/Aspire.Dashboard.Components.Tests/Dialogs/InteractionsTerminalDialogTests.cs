// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
[UseCulture("en-US")]
public sealed class InteractionsTerminalDialogTests : DashboardTestContext
{
    [TestMethod]
    public async Task WorkloadMetadata_IsShownAboveTheInteractiveTerminal()
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var getCut = InteractionsSetupHelpers.SetupDialog<InteractionsTerminalDialog, InteractionsTerminalDialogViewModel>(this, p => p.Content, out var dialogService);
        var viewModel = new InteractionsTerminalDialogViewModel { TerminalId = "terminal", Message = "Message" };
        await dialogService.ShowDialogAsync<InteractionsTerminalDialog>(viewModel, new DialogParameters { Title = "Interaction" });
        var cut = getCut();
        var terminal = cut.FindComponent<TerminalView>().Instance;
        await cut.InvokeAsync(() => terminal.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true,
            Title = "deploy", WorkingDirectory = "/work/app", ProgressState = "warning", ProgressPercentage = 50
        }));
        Assert.AreEqual("deploy", cut.Find(".interaction-terminal-titlebar .terminal-title").TextContent);
        Assert.AreEqual("/work/app", cut.Find(".interaction-terminal-titlebar .terminal-directory").GetAttribute("data-text"));
        Assert.AreEqual("50", cut.Find(".interaction-terminal-titlebar [role=progressbar]").GetAttribute("aria-valuenow"));
        Assert.AreEqual("Message", cut.Find(".interaction-message").TextContent.Trim());
    }

    [TestMethod]
    [DataRow("", "terminal", "terminal")]
    [DataRow("/aspire/nested", "terminal", "terminal")]
    [DataRow("", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B")]
    [DataRow("/aspire/nested", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B")]
    public async Task AppHostTerminalEndpoint_UsesDashboardBaseUri(string pathBase, string terminalId, string escapedTerminalId)
    {
        Services.AddSingleton<NavigationManager>(new TestNavigationManager($"https://dashboard.example{pathBase}/"));
        TerminalSetupHelpers.SetupTerminalView(this, pathBase);
        var getCut = InteractionsSetupHelpers.SetupDialog<InteractionsTerminalDialog, InteractionsTerminalDialogViewModel>(this, p => p.Content, out var dialogService);
        Services.GetRequiredService<NavigationManager>().NavigateTo("consolelogs/resource/other");
        var viewModel = new InteractionsTerminalDialogViewModel { TerminalId = terminalId, Message = "Message" };

        await dialogService.ShowDialogAsync<InteractionsTerminalDialog>(viewModel, new DialogParameters { Title = "Shell" });

        var cut = getCut();
        cut.WaitForAssertion(() => TerminalSetupHelpers.AssertSingleTerminalConnection(this,
            $"wss://dashboard.example{pathBase}/api/apphost-terminal?terminalId={escapedTerminalId}"));
        var terminal = cut.FindComponent<TerminalView>().Instance;
        Assert.IsTrue(terminal.Chromeless);
        Assert.IsTrue(terminal.AutoFit);
        Assert.IsFalse(terminal.ShowDimensionsPicker);
        Assert.IsFalse(terminal.ReadOnly);
        Assert.IsEmpty(cut.FindComponents<TerminalWindowButton>());
        Assert.AreEqual("Message", cut.Find(".interaction-message").TextContent.Trim());

        await cut.InvokeAsync(() => viewModel.UpdateMessageAsync("<strong>Updated</strong>"));
        cut.WaitForAssertion(() => Assert.AreEqual("Updated", cut.Find(".interaction-message strong").TextContent));
        Assert.AreSame(terminal, cut.FindComponent<TerminalView>().Instance);
        TerminalSetupHelpers.AssertSingleTerminalConnection(this,
            $"wss://dashboard.example{pathBase}/api/apphost-terminal?terminalId={escapedTerminalId}");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Cancel work")]
    public async Task PrimaryAction_IsOptionalAndAlwaysCancels(string? buttonText)
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var getCut = InteractionsSetupHelpers.SetupDialog<InteractionsTerminalDialog, InteractionsTerminalDialogViewModel>(this, p => p.Content, out var dialogService);
        var viewModel = new InteractionsTerminalDialogViewModel { TerminalId = "terminal", Message = string.Empty };
        var dialog = await dialogService.ShowDialogAsync<InteractionsTerminalDialog>(viewModel,
            new DialogParameters { PrimaryAction = buttonText, UseCustomFooter = true });
        var cut = getCut();
        var action = cut.FindComponents<FluentButton>().Where(b => b.Instance.Class == "aspire-button aspire-neutral-button").ToList();
        if (string.IsNullOrEmpty(buttonText))
        {
            Assert.IsEmpty(action);
            Assert.IsFalse(dialog.Result.IsCompleted);
            await dialog.CloseAsync().DefaultTimeout();
        }
        else
        {
            var button = Assert.ContainsSingle(action);
            Assert.AreEqual(buttonText, button.Find("fluent-button").TextContent.Trim());
            await cut.InvokeAsync(button.Instance.OnClick.InvokeAsync);
            var result = await dialog.Result.DefaultTimeout();
            Assert.IsFalse(result.Cancelled);
            Assert.AreEqual("cancel", result.Value);
        }
    }

    [TestMethod]
    public async Task Dispose_DisconnectsOnlyTheViewerAndUnsubscribesUpdates()
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var getCut = InteractionsSetupHelpers.SetupDialog<InteractionsTerminalDialog, InteractionsTerminalDialogViewModel>(this, p => p.Content, out var dialogService);
        var viewModel = new InteractionsTerminalDialogViewModel { TerminalId = "terminal", Message = string.Empty };
        var dialog = await dialogService.ShowDialogAsync<InteractionsTerminalDialog>(viewModel, new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.ContainsSingle(i => i.Identifier == "initTerminal", JSInterop.Invocations));

        // Remove the dialog through the renderer so Blazor disposes its entire component subtree.
        var host = Assert.IsInstanceOfType<IRenderedComponent<CascadingValue<IDialogInstance>>>(cut);
        host.Render(parameters => parameters
            .Add(p => p.Value, host.Instance.Value)
            .AddChildContent(string.Empty));

        cut.WaitForAssertion(() => Assert.ContainsSingle(i => i.Identifier == "disposeTerminal", JSInterop.Invocations));
        Assert.IsNull(viewModel.OnInteractionUpdated);
        Assert.IsFalse(dialog.Result.IsCompleted);
        await viewModel.UpdateMessageAsync("After disposal");
        await dialog.CloseAsync().DefaultTimeout();
    }
}
