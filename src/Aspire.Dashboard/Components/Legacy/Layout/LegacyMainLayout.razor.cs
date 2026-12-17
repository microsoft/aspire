// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Legacy.Dialogs;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Legacy.Layout;

public partial class LegacyMainLayout : IGlobalKeydownListener, IAsyncDisposable
{
    private bool _isNavMenuOpen;
    private bool _isDisposing;

    private bool _runSelectionChanged;
    private bool _isSwitchingRuns;
    private bool _hasResourceTerminals;
    // Fluent v5 has no API to notify the provider after mutating an existing toast's options. This value is
    // rendered as an additional provider attribute so changing it forces FluentToastProvider to read them again.
    private int _toastProviderUpdateVersion;

    // Desktop nav rail layout. false = collapsed to icons only (default, most content space,
    // labels still available via each item's tooltip); true = expanded so each item shows its
    // icon on the left and text label on the right. Persisted per-browser in local storage.
    private bool _isNavMenuExpanded;

    private IDisposable? _themeChangedSubscription;
    private IDisposable? _locationChangingRegistration;
    private IJSObjectReference? _jsModule;
    private IJSObjectReference? _keyboardHandlers;
    private DotNetObjectReference<ShortcutManager>? _shortcutManagerReference;
    private DotNetObjectReference<LegacyMainLayout>? _layoutReference;
    private DashboardDialogReference? _openPageDialog;
    private string? _pendingReturnFocusElementId;
    private bool _suppressNextDialogFocusRestore;
    private const string SettingsDialogId = "SettingsDialog";
    private const string HelpDialogId = "HelpDialog";
    private const string AIAgentsDialogId = "AIAgentsDialog";
    private const string NotificationsDialogId = "NotificationsDialog";
    internal const string HelpButtonId = "dashboard-help-button";
    internal const string AIAgentsButtonId = "legacy-dashboard-ai-agents-button";
    internal const string SettingsButtonId = "dashboard-settings-button";
    internal const string RunSelectButtonId = "legacy-dashboard-run-select-button";
    internal const string NavigationButtonId = "dashboard-navigation-button";

    [Inject]
    public required ThemeManager ThemeManager { get; init; }

    [Inject]
    public required IThemeService FluentThemeService { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required ComponentTelemetryContextProvider TelemetryContextProvider { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required ShortcutManager ShortcutManager { get; init; }

    [Inject]
    public required DashboardMessageBarService MessageService { get; init; }

    [Inject]
    public required IOptionsMonitor<DashboardOptions> Options { get; init; }

    [Inject]
    public required ILocalStorage LocalStorage { get; init; }

    [Inject]
    public required ISessionStorage SessionStorage { get; init; }

    [Inject]
    public required IDashboardRunStore RunStore { get; init; }

    [Inject]
    public required IDashboardRunSelection RunSelection { get; init; }

    [Inject]
    public required ILogger<LegacyMainLayout> Logger { get; init; }

    [Inject]
    public required Aspire.Dashboard.Model.INotificationService NotificationService { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    private bool IsTerminalDockEnabled => !_isSwitchingRuns && DashboardClient.IsEnabled && !DashboardClient.IsReadOnly;

    protected override async Task OnInitializedAsync()
    {
        if (RunStore.SupportsRunSelection)
        {
            var selectedRunResult = await SessionStorage.GetAsync<string>(BrowserStorageKeys.SelectedDashboardRunId);
            var selectedRunId = selectedRunResult is { Success: true } ? selectedRunResult.Value : null;
            if (!_runSelectionChanged && !string.IsNullOrEmpty(selectedRunId))
            {
                try
                {
                    RunSelection.SelectRun(selectedRunId);
                }
                catch (Exception exception)
                {
                    Logger.LogError(exception, "Failed to restore dashboard run '{RunId}'. Falling back to the current run.", selectedRunId);
                    RunSelection.SelectRun(runId: null);
                }

                if (RunSelection.SelectedRun.IsCurrent)
                {
                    await SessionStorage.SetAsync(BrowserStorageKeys.SelectedDashboardRunId, string.Empty);
                }
            }
        }

        NotificationService.OnChange += HandleNotificationsChanged;

        // Theme change can be triggered from the settings dialog. This logic applies the new theme to the browser window.
        // Note that this event could be raised from a settings dialog opened in a different browser window.
        _themeChangedSubscription = ThemeManager.OnThemeChanged(async () =>
        {
            if (_jsModule is not null)
            {
                var newValue = ThemeManager.SelectedTheme!;
                await ApplyThemeAsync(newValue);
            }
        });

        _locationChangingRegistration = NavigationManager.RegisterLocationChangingHandler((context) =>
        {
            string? standaloneTarget = null;
            if (!DashboardClient.IsEnabled &&
                TargetLocationInterceptor.InterceptTargetLocation(NavigationManager.BaseUri, context.TargetLocation, out var interceptedTarget))
            {
                standaloneTarget = interceptedTarget;
            }

            var targetLocation = standaloneTarget ?? context.TargetLocation;
            var relativePath = NavigationManager.ToBaseRelativePath(NavigationManager.ToAbsoluteUri(targetLocation).ToString());
            if (!DashboardClient.IsEnabled &&
                relativePath.StartsWith($"{DashboardUrls.ResourceOverviewBasePath}/", StringComparisons.UrlPath))
            {
                // The legacy experience has no named Overview page, so standalone navigation falls back to logs.
                context.PreventNavigation();
                NavigationManager.NavigateTo(TargetLocationInterceptor.LegacyStructuredLogsPath);
            }
            else if (LegacyNavUrls.ShouldRewriteToLegacy(relativePath))
            {
                context.PreventNavigation();
                NavigationManager.NavigateTo($"/legacy/{relativePath.TrimStart('/')}");
            }
            else if (standaloneTarget is not null)
            {
                // A standalone target that is already a legacy page, such as /legacy/resources going to
                // /legacy/structuredlogs, must still replace the original target. Otherwise the legacy resources page,
                // which requires the resource service, is shown.
                context.PreventNavigation();
                NavigationManager.NavigateTo(targetLocation);
            }

            return ValueTask.CompletedTask;
        });

        try
        {
            var result = await JS.InvokeAsync<BrowserInfo>("window.getBrowserInfo");
            TimeProvider.SetBrowserTimeZone(result.TimeZone);
            TimeProvider.SetBrowserTimeFormat(result.Is24HourTime ? TimeFormat.TwentyFourHour : TimeFormat.TwelveHour);
            TelemetryContextProvider.SetBrowserUserAgent(result.UserAgent);

            var timeFormatResult = await LocalStorage.GetAsync<TimeFormat>(BrowserStorageKeys.TimeFormat);
            if (timeFormatResult.Success)
            {
                TimeProvider.SetConfiguredTimeFormat(timeFormatResult.Value);
            }

            // Restore the persisted desktop nav rail layout (collapsed to icons vs. expanded with labels).
            var navExpandedResult = await LocalStorage.GetUnprotectedAsync<bool>(BrowserStorageKeys.NavMenuExpanded);
            if (navExpandedResult.Success)
            {
                _isNavMenuExpanded = navExpandedResult.Value;
            }

            await DisplayUnsecuredEndpointsMessageAsync();
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Dashboard layout initialization stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Dashboard layout initialization stopped because the layout was disposed.");
        }
    }

    private async Task DisplayUnsecuredEndpointsMessageAsync()
    {
        var unsecuredEndpointsMessage = new StringBuilder();
        if (ShouldShowUnsecuredTelemetryMessage())
        {
            unsecuredEndpointsMessage.AppendLine(Loc[nameof(Resources.Layout.MessageUnsecuredEndpointTelemetryBody)]);
        }
        if (ShouldShowUnsecuredApiMessage())
        {
            unsecuredEndpointsMessage.AppendLine(Loc[nameof(Resources.Layout.MessageUnsecuredEndpointApiBody)]);
        }

        if (unsecuredEndpointsMessage.Length > 0)
        {
            // Check UnsecuredTelemetryMessageDismissedKey for backwards compatibility.
            var dismissedInLocalStorage = (await ShouldSkipMessageAsync(LocalStorage, BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey) ||
                await ShouldSkipMessageAsync(LocalStorage, BrowserStorageKeys.UnsecuredTelemetryMessageDismissedKey));

            if (dismissedInLocalStorage)
            {
                // Copy a dismissal made before the cookie existed so it also applies on other ports.
                await MessageDismissedCookie.SetAsync(JS, BrowserStorageKeys.UnsecuredEndpointMessageDismissedCookie);
            }
            else if (!await MessageDismissedCookie.IsSetAsync(JS, BrowserStorageKeys.UnsecuredEndpointMessageDismissedCookie))
            {
                await MessageService.ShowAsync(
                    new DashboardMessageBarContent
                    {
                        Title = Loc[nameof(Resources.Layout.MessageUnsecuredEndpointTitle)],
                        Message = unsecuredEndpointsMessage.ToString(),
                        LinkText = Loc[nameof(Resources.Layout.MessageUnsecuredEndpointLink)],
                        LinkUrl = "https://aka.ms/aspire/api-endpoint-unsecured"
                    },
                    MessageBarIntent.Warning,
                    DashboardUIHelpers.MessageBarSection,
                    async _ =>
                    {
                        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey, true);
                        await MessageDismissedCookie.SetAsync(JS, BrowserStorageKeys.UnsecuredEndpointMessageDismissedCookie);
                    });
            }
        }

        static async Task<bool> ShouldSkipMessageAsync(ILocalStorage localStorage, string storageKey)
        {
            var dismissedResult = await localStorage.GetUnprotectedAsync<bool>(storageKey);
            return dismissedResult.Success && dismissedResult.Value;
        }
    }

    private bool ShouldShowUnsecuredTelemetryMessage()
    {
        // Only show warning if at least one OTLP endpoint is configured
        return (Options.CurrentValue.Otlp.GetGrpcEndpointAddress() != null || Options.CurrentValue.Otlp.GetHttpEndpointAddress() != null) &&
               Options.CurrentValue.Otlp.AuthMode == OtlpAuthMode.Unsecured &&
               !Options.CurrentValue.Otlp.SuppressUnsecuredMessage;
    }

    private bool ShouldShowUnsecuredApiMessage()
    {
        // Only show warning if API is enabled and unsecured
        return !Options.CurrentValue.Api.Disabled.GetValueOrDefault() &&
               Options.CurrentValue.Api.AuthMode == ApiAuthMode.Unsecured;
    }

    private async Task ApplyThemeAsync(string theme)
    {
        var mode = theme switch
        {
            ThemeManager.ThemeSettingDark => ThemeMode.Dark,
            ThemeManager.ThemeSettingLight => ThemeMode.Light,
            _ => ThemeMode.System
        };

        await FluentThemeService.SetThemeAsync(mode);
        ThemeManager.EffectiveTheme = await _jsModule!.InvokeAsync<string>("updateTheme", theme);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_isDisposing)
        {
            return;
        }

        try
        {
            if (firstRender)
            {
                _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-theme.js"]}");
                await ThemeManager.EnsureInitializedAsync();
                await ApplyThemeAsync(ThemeManager.SelectedTheme ?? ThemeManager.ThemeSettingSystem);
                _shortcutManagerReference = DotNetObjectReference.Create(ShortcutManager);
                _layoutReference = DotNetObjectReference.Create(this);
                _keyboardHandlers = await JS.InvokeAsync<IJSObjectReference>("window.registerGlobalKeydownListener", _shortcutManagerReference);
                ShortcutManager.AddGlobalKeydownListener(this);
            }

            if (_pendingReturnFocusElementId is { } elementId && _openPageDialog is null)
            {
                _pendingReturnFocusElementId = null;
                await JS.InvokeVoidAsync("focusElement", elementId);
            }
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Dashboard layout rendering stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Dashboard layout rendering stopped because the layout was disposed.");
        }
    }

    protected override void OnParametersSet()
    {
        if (ViewportInformation.IsDesktop && _isNavMenuOpen)
        {
            _isNavMenuOpen = false;
            CloseMobileNavMenu();
        }
    }

    private string GetDefaultReturnFocusElementId(string desktopButtonId) => ViewportInformation.IsDesktop ? desktopButtonId : NavigationButtonId;

    private async Task SwitchDashboardRunAsync(string? runId)
    {
        _runSelectionChanged = true;
        var selectedRunId = RunSelection.SelectedRun is { IsCurrent: false } selectedRun ? selectedRun.RunId : null;
        if (string.Equals(runId, selectedRunId, StringComparison.Ordinal))
        {
            await SessionStorage.SetAsync(BrowserStorageKeys.SelectedDashboardRunId, runId ?? string.Empty);
            return;
        }

        _isSwitchingRuns = true;
        _hasResourceTerminals = false;
        await InvokeAsync(StateHasChanged);

        try
        {
            RunSelection.SelectRun(runId);
        }
        catch (Exception exception)
        {
            Logger.LogError(
                exception,
                "Failed to switch to dashboard run '{RunId}'. Keeping dashboard run '{SelectedRunId}' selected.",
                runId,
                RunSelection.SelectedRun.RunId);
        }
        finally
        {
            _isSwitchingRuns = false;
            await InvokeAsync(StateHasChanged);
        }

        var persistedRunId = RunSelection.SelectedRun is { IsCurrent: false } actualSelectedRun ? actualSelectedRun.RunId : string.Empty;
        await SessionStorage.SetAsync(BrowserStorageKeys.SelectedDashboardRunId, persistedRunId);
    }

    private string? GetVisibleReturnFocusElementId(string? returnFocusElementId, string desktopButtonId)
    {
        // Dialog launchers move between the desktop header and the mobile navigation menu.
        // Resolve the target when the dialog closes so viewport changes do not focus a removed element.
        return returnFocusElementId is null ? null : GetDefaultReturnFocusElementId(desktopButtonId);
    }

    private Task LaunchHelpAsync() => LaunchHelpAsync(GetDefaultReturnFocusElementId(HelpButtonId));

    private async Task LaunchHelpAsync(string? returnFocusElementId)
    {
        DialogParameters parameters = new()
        {
            Title = Loc[nameof(Resources.Layout.MainLayoutAspireDashboardHelpLink)],
            PrimaryAction = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogClose)],
            PrimaryActionEnabled = true,
            SecondaryAction = null,
            Modal = true,
            Alignment = HorizontalAlignment.Center,
            Width = "700px",
            Id = HelpDialogId,
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose(GetVisibleReturnFocusElementId(returnFocusElementId, HelpButtonId)))
        };

        if (!await CloseOpenPageDialogForReplacementAsync(HelpDialogId).ConfigureAwait(true))
        {
            return;
        }

        _openPageDialog = await DialogService.ShowDialogAsync<LegacyHelpDialog>(parameters).ConfigureAwait(true);
    }

    private void HandleDialogClose(string? returnFocusElementId = null)
    {
        _openPageDialog = null;
        if (!_suppressNextDialogFocusRestore)
        {
            _pendingReturnFocusElementId = returnFocusElementId;
        }
    }

    private async Task<bool> CloseOpenPageDialogForReplacementAsync(string dialogId)
    {
        if (_openPageDialog is null)
        {
            return true;
        }

        if (Equals(_openPageDialog.Id, dialogId) && !_openPageDialog.Result.IsCompleted)
        {
            return false;
        }

        _suppressNextDialogFocusRestore = true;
        try
        {
            await _openPageDialog.CloseAsync();
            _pendingReturnFocusElementId = null;
        }
        finally
        {
            _suppressNextDialogFocusRestore = false;
        }

        return true;
    }

    public async Task LaunchAIAgentsAsync()
    {
        var parameters = new DialogParameters
        {
            Title = Loc[nameof(Resources.Layout.MainLayoutLaunchAIAgents)],
            PrimaryAction = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogClose)],
            PrimaryActionEnabled = true,
            SecondaryAction = null,
            Modal = true,
            Alignment = HorizontalAlignment.Center,
            Width = "700px",
            Id = AIAgentsDialogId,
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose())
        };

        if (!await CloseOpenPageDialogForReplacementAsync(AIAgentsDialogId).ConfigureAwait(true))
        {
            return;
        }

        _openPageDialog = await DialogService.ShowDialogAsync<LegacyAIAgentsDialog>(parameters).ConfigureAwait(true);
    }

    public Task LaunchSettingsAsync() => LaunchSettingsAsync(GetDefaultReturnFocusElementId(SettingsButtonId));

    private async Task LaunchSettingsAsync(string? returnFocusElementId)
    {
        var parameters = new DialogParameters
        {
            Title = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogTitle)],
            PrimaryAction = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogClose)].Value,
            SecondaryAction = null,
            Modal = true,
            Alignment = HorizontalAlignment.Right,
            Width = "300px",
            Id = SettingsDialogId,
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose(GetVisibleReturnFocusElementId(returnFocusElementId, SettingsButtonId)))
        };

        if (!await CloseOpenPageDialogForReplacementAsync(SettingsDialogId).ConfigureAwait(true))
        {
            return;
        }

        // Ensure the currently set theme is immediately available to display in settings dialog.
        await ThemeManager.EnsureInitializedAsync();

        _openPageDialog = await DialogService.ShowPanelAsync<LegacySettingsDialog>(parameters).ConfigureAwait(true);
    }

    public async Task LaunchNotificationsAsync()
    {
        var parameters = new DialogParameters
        {
            Title = Loc[nameof(Resources.Layout.MainLayoutNotificationCenterTitle)],
            PrimaryAction = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogClose)].Value,
            SecondaryAction = null,
            Modal = true,
            Alignment = HorizontalAlignment.Right,
            Width = "350px",
            Id = NotificationsDialogId,
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose())
        };

        if (!await CloseOpenPageDialogForReplacementAsync(NotificationsDialogId).ConfigureAwait(true))
        {
            return;
        }

        _openPageDialog = await DialogService.ShowPanelAsync<NotificationsDialog>(parameters).ConfigureAwait(true);
    }

    private static readonly IReadOnlySet<AspireKeyboardShortcut> s_subscribedShortcuts = new HashSet<AspireKeyboardShortcut>
    {
        AspireKeyboardShortcut.Help,
        AspireKeyboardShortcut.Settings,
        AspireKeyboardShortcut.GoToStructuredLogs,
        AspireKeyboardShortcut.GoToTraces,
        AspireKeyboardShortcut.GoToMetrics
    };

    private static readonly IReadOnlySet<AspireKeyboardShortcut> s_resourceServiceSubscribedShortcuts = new HashSet<AspireKeyboardShortcut>(
        s_subscribedShortcuts)
    {
        AspireKeyboardShortcut.GoToResources,
        AspireKeyboardShortcut.GoToConsoleLogs
    };

    private static readonly IReadOnlySet<AspireKeyboardShortcut> s_resourceTerminalsSubscribedShortcuts = new HashSet<AspireKeyboardShortcut>(
        s_resourceServiceSubscribedShortcuts)
    {
        AspireKeyboardShortcut.GoToTerminals
    };

    public IReadOnlySet<AspireKeyboardShortcut> SubscribedShortcuts =>
        (DashboardClient.IsEnabled, _hasResourceTerminals) switch
        {
            (true, true) => s_resourceTerminalsSubscribedShortcuts,
            (true, false) => s_resourceServiceSubscribedShortcuts,
            _ => s_subscribedShortcuts
        };

    public async Task OnPageKeyDownAsync(AspireKeyboardShortcut shortcut)
    {
        switch (shortcut)
        {
            case AspireKeyboardShortcut.Help:
                await LaunchHelpAsync();
                break;
            case AspireKeyboardShortcut.Settings:
                await LaunchSettingsAsync();
                break;
            case AspireKeyboardShortcut.GoToResources when DashboardClient.IsEnabled:
                NavigationManager.NavigateTo(DashboardUrls.ResourcesUrl());
                break;
            case AspireKeyboardShortcut.GoToConsoleLogs when DashboardClient.IsEnabled:
                NavigationManager.NavigateTo(DashboardUrls.ConsoleLogsUrl());
                break;
            case AspireKeyboardShortcut.GoToStructuredLogs:
                NavigationManager.NavigateTo(DashboardUrls.StructuredLogsUrl());
                break;
            case AspireKeyboardShortcut.GoToTraces:
                NavigationManager.NavigateTo(DashboardUrls.TracesUrl());
                break;
            case AspireKeyboardShortcut.GoToMetrics:
                NavigationManager.NavigateTo(DashboardUrls.MetricsUrl());
                break;
            case AspireKeyboardShortcut.GoToTerminals when DashboardClient.IsEnabled && _hasResourceTerminals:
                NavigationManager.NavigateTo(DashboardUrls.TerminalsUrl());
                break;
        }
    }

    private void CloseMobileNavMenu()
    {
        _isNavMenuOpen = false;
        StateHasChanged();
    }

    private void HandleNotificationsChanged()
    {
        // Resource command toasts and notification-center entries are updated together. Use that notification
        // event to refresh any open toast whose retained ToastOptions instance was mutated with the result.
        _ = InvokeAsync(() =>
        {
            _toastProviderUpdateVersion++;
            StateHasChanged();
        });
    }

    private async Task ToggleNavMenuExpandedAsync()
    {
        _isNavMenuExpanded = !_isNavMenuExpanded;
        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.NavMenuExpanded, _isNavMenuExpanded);
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposing = true;

        _shortcutManagerReference?.Dispose();
        _layoutReference?.Dispose();
        _themeChangedSubscription?.Dispose();
        _locationChangingRegistration?.Dispose();
        NotificationService.OnChange -= HandleNotificationsChanged;
        ShortcutManager.RemoveGlobalKeydownListener(this);

        try
        {
            if (_keyboardHandlers is { } keyboardHandlers)
            {
                await JS.InvokeVoidAsync("window.unregisterGlobalKeydownListener", keyboardHandlers);
            }
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Dashboard keyboard cleanup stopped because the circuit disconnected.");
        }

        await JSInteropHelpers.SafeDisposeAsync(_jsModule);
        await JSInteropHelpers.SafeDisposeAsync(_keyboardHandlers);
    }
}
