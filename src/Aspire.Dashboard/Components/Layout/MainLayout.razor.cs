// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using Aspire.Dashboard.Authentication;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Layout;

public partial class MainLayout : IGlobalKeydownListener, IAsyncDisposable
{
    private bool _isNavMenuOpen;
    private bool _hasRendered;
    private bool _isDisposing;

    private bool _runSelectionChanged;
    private bool _isSwitchingRuns;
    private NavigationAvailability _navigationAvailability = NavigationAvailability.Default;
    // Fluent v5 has no API to notify the provider after mutating an existing toast's options. This value is
    // rendered as an additional provider attribute so changing it forces FluentToastProvider to read them again.
    private int _toastProviderUpdateVersion;

    private IDisposable? _themeChangedSubscription;
    private IDisposable? _locationChangingRegistration;
    private IJSObjectReference? _jsModule;
    private Task<IJSObjectReference>? _jsModuleTask;
    private IJSObjectReference? _keyboardHandlers;
    private DotNetObjectReference<ShortcutManager>? _shortcutManagerReference;
    private DotNetObjectReference<MainLayout>? _layoutReference;
    private DashboardDialogReference? _openPageDialog;
    private TerminalDock? _terminalDock;
    private MobileNavMenu? _mobileNavMenu;
    private string? _pendingReturnFocusElementId;
    private bool _focusSpireAfterHomeNavigation;
    private bool _suppressNextDialogFocusRestore;
    private const string SettingsDialogId = "SettingsDialog";
    private const string HelpDialogId = "HelpDialog";
    private const string NotificationsDialogId = "NotificationsDialog";
    private const string RecordingsDialogId = "RecordingsDialog";
    internal const string HelpButtonId = "dashboard-help-button";
    internal const string SettingsButtonId = "dashboard-settings-button";
    internal const string NavigationButtonId = "dashboard-navigation-button";
    internal const string RunSelectButtonId = "dashboard-run-select-button";
    internal const string SpireButtonId = "dashboard-spire-button";
    internal const string DashboardDocumentationUrl = "https://aspire.dev/dashboard/overview/";
    internal const string AspireRepoUrl = "https://aka.ms/aspire/repo";

    /// <summary>
    /// Name of the section in the desktop navigation row where nested layouts can render page navigation.
    /// </summary>
    internal const string HeaderContextSectionName = "header-context";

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
    public required ILogger<MainLayout> Logger { get; init; }

    [Inject]
    public required DashboardViewPreferences ViewPreferences { get; init; }

    [Inject]
    public required Aspire.Dashboard.Model.INotificationService NotificationService { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    [CascadingParameter]
    public Task<AuthenticationState>? AuthenticationState { get; set; }

    private bool IsTerminalDockEnabled => !_isSwitchingRuns && DashboardClient.IsEnabled && !DashboardClient.IsReadOnly;

    private Task ToggleTerminalDockAsync() => _terminalDock?.ToggleAsync() ?? Task.CompletedTask;

    protected override async Task OnInitializedAsync()
    {
        await DashboardAuthenticationState.EnsureAuthenticatedAsync(Options.CurrentValue, AuthenticationState);

        ViewPreferences.Changed += OnViewPreferencesChanged;
        NotificationService.OnChange += HandleNotificationsChanged;
        DashboardClient.ConnectionStateChanged += OnDashboardConnectionStateChanged;

        // Theme change can be triggered from the settings dialog. This logic applies the new theme to the browser window.
        // Note that this event could be raised from a settings dialog opened in a different browser window.
        _themeChangedSubscription = ThemeManager.OnThemeChanged(async () =>
        {
            if (_hasRendered && !_isDisposing)
            {
                var newValue = ThemeManager.SelectedTheme!;
                await ApplyThemeAsync(newValue);
            }
        });

        // Redirect to the structured logs page if the dashboard has no resource service.
        if (!DashboardClient.IsEnabled)
        {
            _locationChangingRegistration = NavigationManager.RegisterLocationChangingHandler((context) =>
            {
                if (TargetLocationInterceptor.InterceptTargetLocation(NavigationManager.BaseUri, context.TargetLocation, out var newTargetLocation))
                {
                    context.PreventNavigation();
                    NavigationManager.NavigateTo(newTargetLocation);
                }

                return ValueTask.CompletedTask;
            });
        }

        try
        {
            // The layout's own local storage settings share one browser call. The dismissed keys are only needed
            // when there is an unsecured endpoint message to show.
            var unsecuredEndpointsMessage = GetUnsecuredEndpointsMessage();
            var storedSettingsTask = LocalStorage.ReadSnapshotAsync(unsecuredEndpointsMessage is null
                ? [BrowserStorageKeys.TimeFormat]
                : [BrowserStorageKeys.TimeFormat, BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey, BrowserStorageKeys.UnsecuredTelemetryMessageDismissedKey]);

            // Run independent browser storage and JS interop reads concurrently so Blazor Server
            // pipelines them in a single round-trip wave instead of awaiting each sequentially.
            await Task.WhenAll(
                ViewPreferences.EnsureLoadedAsync(),
                RestoreSelectedRunAsync(),
                InitializeBrowserInfoAsync(storedSettingsTask),
                DisplayStartupMessagesAsync(unsecuredEndpointsMessage, storedSettingsTask));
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

    private async Task DisplayStartupMessagesAsync(string? unsecuredEndpointsMessage, Task<ILocalStorageSnapshot> storedSettingsTask)
    {
        if (unsecuredEndpointsMessage is null)
        {
            return;
        }

        // Check UnsecuredTelemetryMessageDismissedKey for backwards compatibility.
        var storedSettings = await storedSettingsTask;
        if (!IsDismissed(storedSettings, BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey) &&
            !IsDismissed(storedSettings, BrowserStorageKeys.UnsecuredTelemetryMessageDismissedKey))
        {
            await ShowUnsecuredEndpointsMessageAsync(unsecuredEndpointsMessage);
        }

        static bool IsDismissed(ILocalStorageSnapshot snapshot, string key)
        {
            var result = snapshot.GetUnprotected<bool>(key);
            return result.Success && result.Value;
        }
    }

    private async Task RestoreSelectedRunAsync()
    {
        if (!RunStore.SupportsRunSelection)
        {
            return;
        }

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

    private async Task InitializeBrowserInfoAsync(Task<ILocalStorageSnapshot> storedSettingsTask)
    {
        var result = await JS.InvokeAsync<BrowserInfo>("window.getBrowserInfo");
        TimeProvider.SetBrowserTimeZone(result.TimeZone);
        TimeProvider.SetBrowserTimeFormat(result.Is24HourTime ? TimeFormat.TwentyFourHour : TimeFormat.TwelveHour);
        TelemetryContextProvider.SetBrowserUserAgent(result.UserAgent);

        // Apply the stored time format after the browser's so the user's configured choice wins.
        var timeFormatResult = (await storedSettingsTask).Get<TimeFormat>(BrowserStorageKeys.TimeFormat);
        if (timeFormatResult.Success)
        {
            TimeProvider.SetConfiguredTimeFormat(timeFormatResult.Value);
        }
    }

    private string? GetUnsecuredEndpointsMessage()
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

        return unsecuredEndpointsMessage.Length > 0 ? unsecuredEndpointsMessage.ToString() : null;
    }

    private Task ShowUnsecuredEndpointsMessageAsync(string unsecuredEndpointsMessage)
    {
        return MessageService.ShowAsync(
            new DashboardMessageBarContent
            {
                Title = Loc[nameof(Resources.Layout.MessageUnsecuredEndpointTitle)],
                Message = unsecuredEndpointsMessage,
                LinkText = Loc[nameof(Resources.Layout.MessageUnsecuredEndpointLink)],
                LinkUrl = "https://aka.ms/aspire/api-endpoint-unsecured"
            },
            MessageBarIntent.Warning,
            DashboardUIHelpers.MessageBarSection,
            _ => LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.UnsecuredEndpointMessageDismissedKey, true));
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

    private static ThemeMode GetThemeMode(string theme) => theme switch
    {
        ThemeManager.ThemeSettingDark => ThemeMode.Dark,
        ThemeManager.ThemeSettingLight => ThemeMode.Light,
        _ => ThemeMode.System
    };

    private async Task ApplyThemeAsync(string theme)
    {
        var setFluentThemeTask = FluentThemeService.SetThemeAsync(GetThemeMode(theme));
        var moduleTask = GetThemeModuleAsync();

        await Task.WhenAll(setFluentThemeTask, moduleTask);
        if (!_isDisposing && moduleTask.Result is { } module)
        {
            ThemeManager.EffectiveTheme = await module.InvokeAsync<string>("updateTheme", theme);
        }
    }

    private async Task<IJSObjectReference?> GetThemeModuleAsync()
    {
        if (_jsModule is not null)
        {
            return _jsModule;
        }

        if (_isDisposing)
        {
            return null;
        }

        var moduleTask = _jsModuleTask ??= JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-theme.js"]}").AsTask();
        try
        {
            var module = await moduleTask;
            if (_isDisposing)
            {
                if (ReferenceEquals(_jsModuleTask, moduleTask))
                {
                    _jsModuleTask = null;
                    await JSInteropHelpers.SafeDisposeAsync(module);
                }
                return null;
            }

            return _jsModule = module;
        }
        catch
        {
            if (ReferenceEquals(_jsModuleTask, moduleTask))
            {
                _jsModuleTask = null;
            }
            throw;
        }
    }

    private async Task InitializeThemeAsync()
    {
        await ThemeManager.EnsureInitializedAsync();

        // app-theme-bootstrap.js and app-theme.js already applied the initial theme and refreshed the
        // theme cookie before Blazor booted, and ThemeManager.EnsureInitializedAsync() populated
        // EffectiveTheme from the browser. Only Fluent's theme service needs the initial mode here;
        // app-theme.js is imported lazily if the user later changes the theme in Settings.
        await FluentThemeService.SetThemeAsync(GetThemeMode(ThemeManager.SelectedTheme ?? ThemeManager.ThemeSettingSystem));
    }

    private async Task RegisterGlobalKeydownListenerAsync()
    {
        _shortcutManagerReference = DotNetObjectReference.Create(ShortcutManager);
        _layoutReference = DotNetObjectReference.Create(this);
        var keyboardHandlers = await JS.InvokeAsync<IJSObjectReference>("window.registerGlobalKeydownListener", _shortcutManagerReference);
        if (_isDisposing)
        {
            await JS.InvokeVoidAsync("window.unregisterGlobalKeydownListener", keyboardHandlers);
            await JSInteropHelpers.SafeDisposeAsync(keyboardHandlers);
            return;
        }

        _keyboardHandlers = keyboardHandlers;
        ShortcutManager.AddGlobalKeydownListener(this);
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
                _hasRendered = true;
                await Task.WhenAll(
                    InitializeThemeAsync(),
                    RegisterGlobalKeydownListenerAsync());
            }

            if (_pendingReturnFocusElementId is { } elementId && _openPageDialog is null)
            {
                _pendingReturnFocusElementId = null;
                await JS.InvokeVoidAsync("focusElement", elementId);
            }

            if (_focusSpireAfterHomeNavigation && IsHome)
            {
                _focusSpireAfterHomeNavigation = false;
                await JS.InvokeVoidAsync("focusElement", SpireButtonId);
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

    internal async Task SwitchDashboardRunAsync(string? runId)
    {
        _runSelectionChanged = true;
        var selectedRunId = RunSelection.SelectedRun is { IsCurrent: false } selectedRun ? selectedRun.RunId : null;
        if (string.Equals(runId, selectedRunId, StringComparison.Ordinal))
        {
            await SessionStorage.SetAsync(BrowserStorageKeys.SelectedDashboardRunId, runId ?? string.Empty);
            return;
        }

        _isSwitchingRuns = true;
        _navigationAvailability = NavigationAvailability.Default;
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

    private Task LaunchHelpAsync() => LaunchHelpAsync(GetDefaultReturnFocusElementId(HelpButtonId), HelpDialogTab.KeyboardShortcuts);

    private Task LaunchDocumentationHelpAsync() => LaunchHelpAsync(GetDefaultReturnFocusElementId(HelpButtonId), HelpDialogTab.Documentation);

    private async Task LaunchHelpAsync(string? returnFocusElementId, HelpDialogTab tab)
    {
        DialogParameters parameters = new()
        {
            Title = Loc[nameof(Resources.Layout.MainLayoutHelp)],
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

        _openPageDialog = await DialogService.ShowDialogAsync<HelpDialog>(tab, parameters).ConfigureAwait(true);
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
            Width = "min(480px, calc(100vw - 24px))",
            Id = SettingsDialogId,
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose(GetVisibleReturnFocusElementId(returnFocusElementId, SettingsButtonId)))
        };

        if (!await CloseOpenPageDialogForReplacementAsync(SettingsDialogId).ConfigureAwait(true))
        {
            return;
        }

        // Ensure the currently set theme is immediately available to display in settings dialog.
        await ThemeManager.EnsureInitializedAsync();

        _openPageDialog = await DialogService.ShowPanelAsync<SettingsDialog>(parameters).ConfigureAwait(true);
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

    private Task GoHomeFromMobileLogoAsync(MouseEventArgs args)
    {
        // Keyboard activation replaces the focused link with the Home logo button.
        _focusSpireAfterHomeNavigation = SpiresEnabled && args.Detail == 0;
        return GoToAllResourcesAsync();
    }

    // The brand links open the dashboard's home, the table of every resource. Home has no selection, and
    // going there is a fresh start, so the stored selection is cleared: the overview doesn't restore it afterwards.
    // The links keep "/" as their address, so opening them in a new tab shows the same view.
    internal async Task GoToAllResourcesAsync()
    {
        if (!DashboardClient.IsEnabled)
        {
            NavigationManager.NavigateTo(DashboardUrls.HomeUrl());
            return;
        }

        // The resources layout holds a tab chosen while this navigation is in flight, and opens it once home is
        // showing (see ResourcesLayout.OnHomeNavigationStarting).
        HomeNavigationStarting?.Invoke();

        // Navigate before awaiting the storage write, so nothing else, such as that tab, can navigate in between.
        // Both go to the browser as interop calls, in order, so the selection is cleared before home loads.
        var clearSelection = SessionStorage.SetAsync(BrowserStorageKeys.LastSelectedResources, new List<string>());
        NavigationManager.NavigateTo(DashboardUrls.HomeUrl());
        await clearSelection;
    }

    /// <summary>
    /// Raised when the brand starts a navigation to the dashboard's home, before the location changes.
    /// </summary>
    internal event Action? HomeNavigationStarting;

    // The entries the current page lists at the top of the narrow layout's navigation menu, such as the resource views
    // that the desktop header shows as tabs.
    private Func<IEnumerable<MobileNavMenuEntry>>? _pageNavMenuEntries;

    internal void SetPageNavMenuEntries(Func<IEnumerable<MobileNavMenuEntry>> entries)
    {
        _pageNavMenuEntries = entries;
        RefreshPageNavMenu();
    }

    internal void RefreshPageNavMenuEntries(Func<IEnumerable<MobileNavMenuEntry>>? entries)
    {
        if (entries is not null && ReferenceEquals(_pageNavMenuEntries, entries))
        {
            RefreshPageNavMenu();
        }
    }

    // Only clears the entries if they're still the caller's, so a page being disposed doesn't remove the entries of the
    // page that replaced it.
    internal void ClearPageNavMenuEntries(Func<IEnumerable<MobileNavMenuEntry>>? entries)
    {
        if (entries is not null && ReferenceEquals(_pageNavMenuEntries, entries))
        {
            _pageNavMenuEntries = null;
            RefreshPageNavMenu();
        }
    }

    private void RefreshPageNavMenu()
    {
        if (!_isDisposing && !ViewportInformation.IsDesktop && _isNavMenuOpen)
        {
            _mobileNavMenu?.RefreshPageEntries(_pageNavMenuEntries);
        }
    }

    private int _spireCount = 1;

    private bool SpiresEnabled => ConnectedSpires.IsEnabled(DashboardClient);

    // On Home, the logo of an app with Connected Spires cycles instead of navigating.
    private bool ShowsSpireButton => IsHome && SpiresEnabled;

    private string SpireName => _spireCount switch
    {
        2 => Loc[nameof(Resources.Layout.MainLayoutTwospire)],
        3 => Loc[nameof(Resources.Layout.MainLayoutTrispire)],
        4 => Loc[nameof(Resources.Layout.MainLayoutFourspire)],
        _ => Loc[nameof(Resources.Layout.MainLayoutAspire)]
    };

    private string? SpireTooltip => _spireCount > 1 ? SpireName : null;

    private string SpireButtonLabel => string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Layout.MainLayoutChangeLogo)], SpireName);

    private void AddSpire() => _spireCount = _spireCount % SpireMark.MaxCount + 1;

    // Whether the dashboard's home, "/", is showing: the table of every resource.
    private bool IsHome =>
        NavigationManager.ToBaseRelativePath(NavigationManager.ToAbsoluteUri(NavigationManager.Uri).GetLeftPart(UriPartial.Path)).Trim('/').Length == 0;

    private async Task LaunchRecordingsAsync()
    {
        var parameters = new DialogParameters
        {
            Title = Loc[nameof(Resources.Layout.DashboardRunSelectTitle)],
            PrimaryAction = Loc[nameof(Resources.Layout.MainLayoutSettingsDialogClose)].Value,
            SecondaryAction = null,
            Modal = true,
            Alignment = HorizontalAlignment.Right,
            Width = "350px",
            Id = RecordingsDialogId,
            // The recordings button is in the header on every viewport, so focus always returns to it.
            OnDialogClosing = EventCallback.Factory.Create<IDialogInstance>(this, _ => HandleDialogClose(RunSelectButtonId))
        };

        if (!await CloseOpenPageDialogForReplacementAsync(RecordingsDialogId).ConfigureAwait(true))
        {
            return;
        }

        var content = new DashboardRunsDialogContent(RunSelection.SelectedRun.RunId, SwitchDashboardRunAsync);
        _openPageDialog = await DialogService.ShowPanelAsync<DashboardRunsDialog>(content, parameters).ConfigureAwait(true);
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
        AspireKeyboardShortcut.GoToConsoleLogs,
        AspireKeyboardShortcut.GoToParameters,
        AspireKeyboardShortcut.GoToExtensions
    };

    public IReadOnlySet<AspireKeyboardShortcut> SubscribedShortcuts
    {
        get
        {
            if (!DashboardClient.IsEnabled)
            {
                return s_subscribedShortcuts;
            }

            var shortcuts = new HashSet<AspireKeyboardShortcut>(s_resourceServiceSubscribedShortcuts);
            if (Options.CurrentValue.UI.DisableResourceGraph != true)
            {
                shortcuts.Add(AspireKeyboardShortcut.GoToGraph);
            }
            if (_navigationAvailability.HasResourceTerminals)
            {
                shortcuts.Add(AspireKeyboardShortcut.GoToTerminals);
            }

            return shortcuts;
        }
    }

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
                NavigationManager.NavigateTo(DashboardUrls.ResourceListUrl());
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
            case AspireKeyboardShortcut.GoToTerminals when DashboardClient.IsEnabled && _navigationAvailability.HasResourceTerminals:
                NavigationManager.NavigateTo(DashboardUrls.TerminalsUrl());
                break;
            case AspireKeyboardShortcut.GoToParameters when DashboardClient.IsEnabled:
                NavigationManager.NavigateTo(DashboardUrls.ParametersUrl());
                break;
            case AspireKeyboardShortcut.GoToGraph when DashboardClient.IsEnabled && Options.CurrentValue.UI.DisableResourceGraph != true:
                await ViewPreferences.SetGroupOverviewAsync(GroupOverview.Graph);
                NavigationManager.NavigateTo(DashboardUrls.ResourceListUrl());
                break;
            case AspireKeyboardShortcut.GoToExtensions when DashboardClient.IsEnabled:
                NavigationManager.NavigateTo(DashboardUrls.ExtensionsUrl());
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

    private void OnViewPreferencesChanged() => _ = InvokeAsync(StateHasChanged);

    // The app name arrives, or changes after a reconnect, when the client connects. Whether the logo cycles
    // depends on that name.
    private void OnDashboardConnectionStateChanged(DashboardConnectionState state)
    {
        if (state is DashboardConnectionState.Connected)
        {
            _ = InvokeAsync(StateHasChanged);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposing = true;
        ViewPreferences.Changed -= OnViewPreferencesChanged;
        DashboardClient.ConnectionStateChanged -= OnDashboardConnectionStateChanged;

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
