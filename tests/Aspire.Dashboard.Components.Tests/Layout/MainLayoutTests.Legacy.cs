// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Legacy.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Layout;

public partial class MainLayoutTests
{
    [Fact]
    public async Task LegacyHeader_AIAgentsOpensDedicatedDialog()
    {
        var openedDialogIds = new List<string?>();
        var dialogService = new TestDialogService(onShowDialog: (_, parameters) =>
        {
            openedDialogIds.Add(parameters.Id);
            return Task.CompletedTask;
        });
        SetupMainLayoutServices(dialogService: dialogService);
        var cut = Render<LegacyMainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        await cut.InvokeAsync(() => cut.Find($"#{LegacyMainLayout.AIAgentsButtonId}").Click());

        Assert.Equal(["AIAgentsDialog"], openedDialogIds);
    }

    [Fact]
    public async Task LegacySettings_PendingPreferences_DoesNotReplaceNotifications()
    {
        var preferencesReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishPreferencesRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localStorage = new TestLocalStorage
        {
            OnBeforeGetUnprotectedAsync = key =>
            {
                if (key == BrowserStorageKeys.ShowAllResourceUrls)
                {
                    preferencesReadStarted.TrySetResult();
                    return finishPreferencesRead.Task;
                }

                return Task.CompletedTask;
            }
        };
        var openedDialogIds = new List<string?>();
        var dialogService = new TestDialogService(onShowDialog: (_, parameters) =>
        {
            openedDialogIds.Add(parameters.Id);
            return Task.CompletedTask;
        });
        SetupMainLayoutServices(localStorage: localStorage, dialogService: dialogService);
        var cut = Render<LegacyMainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        var settingsLaunch = cut.InvokeAsync(cut.Instance.LaunchSettingsAsync);
        try
        {
            await preferencesReadStarted.Task.DefaultTimeout();
            await cut.InvokeAsync(cut.Instance.LaunchNotificationsAsync).DefaultTimeout();
        }
        finally
        {
            finishPreferencesRead.TrySetResult();
        }

        await settingsLaunch.DefaultTimeout();
        Assert.Equal(["NotificationsDialog"], openedDialogIds);
    }

    [Fact]
    public async Task LegacyNotifications_WhileHelpIsOpening_ReplacesHelp()
    {
        var helpOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHelpOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openedDialogIds = new List<string?>();
        var dialogService = new TestDialogService(onShowDialog: (_, parameters) =>
        {
            openedDialogIds.Add(parameters.Id);
            if (parameters.Id == "HelpDialog")
            {
                helpOpening.TrySetResult();
                return finishHelpOpening.Task;
            }

            return Task.CompletedTask;
        });
        SetupMainLayoutServices(dialogService: dialogService);
        var cut = Render<LegacyMainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        var helpLaunch = cut.InvokeAsync(() => cut.Instance.OnPageKeyDownAsync(AspireKeyboardShortcut.Help));
        IDialogInstance helpDialog;
        Task notificationsLaunch;
        try
        {
            await helpOpening.Task.DefaultTimeout();
            helpDialog = Assert.IsAssignableFrom<IDialogInstance>(dialogService.LastInstance);
            notificationsLaunch = cut.InvokeAsync(cut.Instance.LaunchNotificationsAsync);
        }
        finally
        {
            await cut.InvokeAsync(finishHelpOpening.SetResult).DefaultTimeout();
        }

        await Task.WhenAll(helpLaunch, notificationsLaunch).DefaultTimeout();
        Assert.True(helpDialog.Result.IsCompletedSuccessfully);
        Assert.Equal(["HelpDialog", "NotificationsDialog"], openedDialogIds);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/graph")]
    [InlineData("/legacy")]
    [InlineData("/legacy/resources")]
    [InlineData("/resources")]
    [InlineData("/resources/api")]
    [InlineData("/RESOURCES/frontend%20web?pane=telemetry#details")]
    public void LegacyStandalone_ResourcePagesNavigateToLegacyStructuredLogs(string url)
    {
        SetupMainLayoutServices(dashboardClient: new TestDashboardClient(isEnabled: false));
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        Render<LegacyMainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        navigationManager.NavigateTo(url);

        Assert.Equal(navigationManager.ToAbsoluteUri(TargetLocationInterceptor.LegacyStructuredLogsPath).AbsoluteUri, navigationManager.Uri);
    }

    [Theory]
    [InlineData("/structuredlogs/resource/api?logLevel=error", "/legacy/structuredlogs/resource/api?logLevel=error")]
    [InlineData("/metrics/resource/api?duration=5", "/legacy/metrics/resource/api?duration=5")]
    public void LegacyStandalone_TelemetryPagesKeepResourceAndQuery(string url, string expectedUrl)
    {
        SetupMainLayoutServices(dashboardClient: new TestDashboardClient(isEnabled: false));
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        Render<LegacyMainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        navigationManager.NavigateTo(url);

        Assert.Equal(navigationManager.ToAbsoluteUri(expectedUrl).AbsoluteUri, navigationManager.Uri);
    }
}
