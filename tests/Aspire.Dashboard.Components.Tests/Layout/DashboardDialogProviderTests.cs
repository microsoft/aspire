// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Layout;

public class DashboardDialogProviderTests : DashboardTestContext
{
    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.DashboardCultures), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Confirmation_RendersDashboardLabels(string cultureName) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, async () =>
        {
            FluentUISetupHelpers.SetupDialogInfrastructure(this);
            Assert.IsType<DashboardFluentLocalizer>(Services.GetRequiredService<IFluentLocalizer>());
            var cut = Render<DashboardDialogProvider>();
            var service = Services.GetRequiredService<DashboardDialogService>();
            Task<DialogResult> confirmation = null!;
            await cut.InvokeAsync(() => { confirmation = service.ShowConfirmationAsync("Confirm the action"); });
            var dialog = cut.FindComponent<FluentDialog>().Instance;
            await RaiseOpeningAsync(cut, dialog.Id!);

            var buttons = cut.FindAll("fluent-dialog fluent-button")
                .Select(button => button.TextContent.Trim())
                .Where(text => text.Length != 0);
            Assert.Equal([FluentComponents.MessageBox_ButtonYes, FluentComponents.MessageBox_ButtonNo], buttons);
            Assert.Contains(FluentComponents.MessageBox_Confirmation, cut.Find("fluent-dialog").TextContent, StringComparison.Ordinal);

            await cut.InvokeAsync(() => dialog.Instance!.CloseAsync(DialogResult.Ok(true)));
            Assert.False((await confirmation).Cancelled);
        });

    [Fact]
    public async Task Confirmation_RendersLabelsFromDashboardResources()
    {
        // FluentComponents is untranslated for now, so its values match Fluent UI's built-in English text. A sentinel
        // localizer shows the labels come from the dashboard resources. DashboardFluentLocalizer always calls the
        // indexer that takes arguments, which the test localizer formats as "Localized:{key}:".
        Services.AddSingleton<IStringLocalizer<FluentComponents>>(new TestStringLocalizer<FluentComponents>());
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var cut = Render<DashboardDialogProvider>();
        var service = Services.GetRequiredService<DashboardDialogService>();
        Task<DialogResult> confirmation = null!;
        await cut.InvokeAsync(() => { confirmation = service.ShowConfirmationAsync("Confirm the action"); });
        var dialog = cut.FindComponent<FluentDialog>().Instance;
        await RaiseOpeningAsync(cut, dialog.Id!);

        var buttons = cut.FindAll("fluent-dialog fluent-button")
            .Select(button => button.TextContent.Trim())
            .Where(text => text.Length != 0);
        Assert.Equal(["Localized:MessageBox_ButtonYes:", "Localized:MessageBox_ButtonNo:"], buttons);
        Assert.Contains("Localized:MessageBox_Confirmation:", cut.Find("fluent-dialog").TextContent, StringComparison.Ordinal);

        await cut.InvokeAsync(() => dialog.Instance!.CloseAsync(DialogResult.Ok(true)));
        Assert.False((await confirmation).Cancelled);
    }

    [Fact]
    public void SecuredMode_UnauthenticatedUser_Throws()
    {
        var authorizationContext = this.AddAuthorization();
        authorizationContext.SetNotAuthorized();
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var options = new DashboardOptions();
        options.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
        Services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(options));

        var exception = Assert.Throws<InvalidOperationException>(() => Render<DashboardDialogProvider>());
        Assert.Equal("Dashboard authentication is required, but the current user is not authenticated.", exception.Message);
    }

    [Theory]
    [InlineData("/traces")]
    [InlineData("/?hiddenTypes=Container")]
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
            Assert.Empty(cut.FindComponents<FluentDialog>());
            Assert.True(first.IsCompletedSuccessfully);
            Assert.True(second.IsCompletedSuccessfully);
            Assert.Equal(["second", "first"], closed);
        });
        Assert.True((await first).Cancelled);
        Assert.True((await second).Cancelled);

        var reopened = await OpenAsync(cut, "reopened", drawer: false, onStateChange: null);
        Assert.False(reopened.IsCompleted);
        await cut.InvokeAsync(() => navigation.NavigateTo("/metrics"));
        cut.WaitForAssertion(() => Assert.True(reopened.IsCompletedSuccessfully));
        Assert.True((await reopened).Cancelled);
    }

    [Fact]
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
        Assert.All(confirmations, confirmation => Assert.False(confirmation.IsCompleted));

        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/traces"));

        // Queued confirmations can complete after the last dialog render without triggering another render.
        var results = await Task.WhenAll(confirmations).WaitAsync(DefaultWaitTimeout);
        Assert.All(results, result => Assert.True(result.Cancelled));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<FluentDialog>()));

        Task<DialogResult> newConfirmation = null!;
        await cut.InvokeAsync(() => { newConfirmation = service.ShowConfirmationAsync("Confirmation after navigation"); });
        var newDialog = cut.FindComponent<FluentDialog>().Instance;
        await RaiseOpeningAsync(cut, newDialog.Id!);
        await cut.InvokeAsync(() => newDialog.Instance!.CloseAsync(DialogResult.Ok(true)));
        Assert.False((await newConfirmation).Cancelled);
    }

    [Fact]
    public async Task DisposedProvider_UnsubscribesFromNavigation()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var cut = Render<DashboardDialogProvider>();
        await DisposeComponentsAsync();
        var plainProvider = Render<FluentDialogProvider>();
        var result = await OpenAsync(plainProvider, "after-dispose", drawer: false, onStateChange: null);

        await plainProvider.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/traces"));

        Assert.False(result.IsCompleted);
        var dialog = plainProvider.FindComponent<FluentDialog>().Instance.Instance!;
        await plainProvider.InvokeAsync(dialog.CloseAsync);
        Assert.True(result.IsCompletedSuccessfully);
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