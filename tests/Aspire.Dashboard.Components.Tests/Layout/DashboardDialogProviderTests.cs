// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
public class DashboardDialogProviderTests : DashboardTestContext
{
    [TestMethod]
    public void SecuredMode_UnauthenticatedUser_Throws()
    {
        var authorizationContext = this.AddAuthorization();
        authorizationContext.SetNotAuthorized();
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var options = new DashboardOptions();
        options.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
        Services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options));

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => Render<DashboardDialogProvider>());
        Assert.AreEqual("Dashboard authentication is required, but the current user is not authenticated.", exception.Message);
    }

    [TestMethod]
    [DataRow("/traces")]
    [DataRow("/?hiddenTypes=Container")]
    public async Task Navigation_CancelsDialogsAndDrawers(string destination)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var cut = Render<DashboardDialogProvider>();
        var navigation = Services.GetRequiredService<NavigationManager>();
        var closed = new List<string>();
        var first = await OpenAsync(cut, "first", drawer: false, OnStateChange);
        var second = await OpenAsync(cut, "second", drawer: true, OnStateChange);

        void OnStateChange(DialogEventArgs args)
        {
            if (args.State == DialogState.Closing)
            {
                closed.Add(args.Instance!.Id);
                navigation.NavigateTo(destination + "#closing");
            }
        }

        await cut.InvokeAsync(() => navigation.NavigateTo(destination));

        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindComponents<FluentDialog>());
            Assert.IsTrue(first.IsCompletedSuccessfully);
            Assert.IsTrue(second.IsCompletedSuccessfully);
            Assert.AreSequenceEqual(["second", "first"], closed);
        });
        Assert.IsTrue((await first).Cancelled);
        Assert.IsTrue((await second).Cancelled);

        var reopened = await OpenAsync(cut, "reopened", drawer: false, onStateChange: null);
        Assert.IsFalse(reopened.IsCompleted);
        await cut.InvokeAsync(() => navigation.NavigateTo("/metrics"));
        cut.WaitForAssertion(() => Assert.IsTrue(reopened.IsCompletedSuccessfully));
        Assert.IsTrue((await reopened).Cancelled);
    }

    [TestMethod]
    public async Task Navigation_CancelsOpenAndQueuedConfirmations()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var cut = Render<DashboardDialogProvider>();
        var service = Services.GetRequiredService<DashboardDialogService>();
        Task<DialogResult>[] confirmations = [];
        await cut.InvokeAsync(() =>
        {
            confirmations =
            [
                service.ShowConfirmationAsync("First confirmation"),
                service.ShowConfirmationAsync("Second confirmation"),
                service.ShowConfirmationAsync("Third confirmation")
            ];
        });
        var dialog = cut.FindComponent<FluentDialog>().Instance;
        await RaiseOpeningAsync(cut, dialog.Id!);
        AssertEx.All(confirmations, confirmation => Assert.IsFalse(confirmation.IsCompleted));

        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/traces"));

        // Queued confirmations can complete after the last dialog render without triggering another render.
        var results = await Task.WhenAll(confirmations).WaitAsync(DefaultWaitTimeout);
        AssertEx.All(results, result => Assert.IsTrue(result.Cancelled));
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindComponents<FluentDialog>()));

        Task<DialogResult> newConfirmation = null!;
        await cut.InvokeAsync(() => { newConfirmation = service.ShowConfirmationAsync("Confirmation after navigation"); });
        var newDialog = cut.FindComponent<FluentDialog>().Instance;
        await RaiseOpeningAsync(cut, newDialog.Id!);
        await cut.InvokeAsync(() => newDialog.Instance!.CloseAsync(DialogResult.Ok(true)));
        Assert.IsFalse((await newConfirmation).Cancelled);
    }

    [TestMethod]
    public async Task DisposedProvider_UnsubscribesFromNavigation()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var cut = Render<DashboardDialogProvider>();
        await DisposeComponentsAsync();
        var plainProvider = Render<FluentDialogProvider>();
        var result = await OpenAsync(plainProvider, "after-dispose", drawer: false, onStateChange: null);

        await plainProvider.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/traces"));

        Assert.IsFalse(result.IsCompleted);
        var dialog = plainProvider.FindComponent<FluentDialog>().Instance.Instance!;
        await plainProvider.InvokeAsync(dialog.CloseAsync);
        Assert.IsTrue(result.IsCompletedSuccessfully);
    }

    private async Task<Task<DialogResult>> OpenAsync(IRenderedComponent<IComponent> cut, string id, bool drawer, Action<DialogEventArgs>? onStateChange)
    {
        var service = Services.GetRequiredService<IDialogService>();
        Task<DialogResult> result = null!;
        await cut.InvokeAsync(() =>
        {
            var options = new DialogOptions { Id = id, OnStateChange = onStateChange };
            result = drawer
                ? service.ShowDrawerAsync<FluentDialogBody>(options)
                : service.ShowDialogAsync<FluentDialogBody>(options);
        });
        await RaiseOpeningAsync(cut, id);

        return result;
    }

    private static Task RaiseOpeningAsync(IRenderedComponent<IComponent> cut, string id)
    {
        return cut.InvokeAsync(() => cut.Find($"#{id}").TriggerEvent("ondialogbeforetoggle", new DialogToggleEventArgs
        {
            Id = id,
            Type = "beforetoggle",
            OldState = "closed",
            NewState = "open"
        }));
    }
}