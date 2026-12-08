// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Controls;

public sealed record SummaryDetailsSize(Orientation Orientation, float Panel1Fraction);

public partial class SummaryDetailsView<T> : IGlobalKeydownListener, IDisposable
{
    [Parameter]
    public RenderFragment? Summary { get; set; }

    [Parameter]
    public RenderFragment<T>? Details { get; set; }

    [Parameter]
    public bool ShowDetails { get; set; }

    [Parameter]
    public string? DetailsTitle { get; set; }

    [Parameter]
    public Orientation Orientation { get; set; } = Orientation.Horizontal;

    [Parameter]
    public EventCallback OnDismiss { get; set; }

    [Parameter]
    public EventCallback<SummaryDetailsSize> OnResize { get; set; }

    [Parameter]
    public bool RememberSize { get; set; } = true;

    [Parameter]
    public bool RememberOrientation { get; set; } = true;

    [Parameter, EditorRequired]
    public T? SelectedValue { get; set; }

    /// <summary>
    /// Overrides the default key used to store the splitter size and orientation in local storage.
    /// By default, the key is based on the current URL. If you have multiple instances of this control
    /// on a page or want to share the same settings across multiple pages, you can set this property
    /// </summary>
    [Parameter]
    public string? ViewKey { get; set; }

    [Parameter]
    public RenderFragment<T>? DetailsTitleTemplate { get; set; }

    [Inject]
    public required ILocalStorage LocalStore { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required ShortcutManager ShortcutManager { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    private float _panel1Fraction;

    private string _panel1Size { get; set; } = "50%";
    private string _panel2Size { get; set; } = "50%";
    private bool _internalShowDetails;
    private bool? _lastIsDesktop;
    private FluentMultiSplitter? _splitterRef;

    public string EffectivePanel1Size => ViewportInformation.IsDesktop ? _panel1Size : "100%";
    public string EffectivePanel2Size => ViewportInformation.IsDesktop ? _panel2Size : "0";

    public string PanelMinimumSize => ViewportInformation.IsDesktop ? "150px" : "0";

    protected override void OnInitialized()
    {
        ResetPanelSizes();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
        {
            ShortcutManager.AddGlobalKeydownListener(this);
        }
    }
    protected override async Task OnParametersSetAsync()
    {
        var viewportChanged = _lastIsDesktop is not null && _lastIsDesktop != ViewportInformation.IsDesktop;
        _lastIsDesktop = ViewportInformation.IsDesktop;

        // Is visible state changing?
        if (ShowDetails != _internalShowDetails)
        {
            // If show details is changing from false to true, read saved state.
            if (ShowDetails && (RememberOrientation || RememberSize))
            {
                var viewKey = GetStorageViewKey();
                var (rememberOrientation, rememberSize) = (RememberOrientation, RememberSize);
                var orientationKey = BrowserStorageKeys.SplitterOrientationKey(viewKey);
                string[] keys = (rememberOrientation, rememberSize) switch
                {
                    // The stored orientation determines which size to use, so fetch both sizes in the same read.
                    (true, true) => [orientationKey, BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation.Horizontal), BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation.Vertical)],
                    (true, false) => [orientationKey],
                    _ => [BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation)]
                };

                var snapshot = await LocalStore.ReadSnapshotAsync(keys);
                if (rememberOrientation)
                {
                    var orientationResult = snapshot.GetUnprotected<Orientation>(orientationKey);
                    if (orientationResult.Success)
                    {
                        Orientation = orientationResult.Value;
                    }
                }

                if (rememberSize)
                {
                    var sizeKey = BrowserStorageKeys.SplitterSizeKey(viewKey, Orientation);
                    var panel1FractionResult = keys.Contains(sizeKey, StringComparer.Ordinal)
                        ? snapshot.GetUnprotected<float>(sizeKey)
                        : await LocalStore.GetUnprotectedAsync<float>(sizeKey);
                    if (panel1FractionResult.Success)
                    {
                        var fraction = Math.Clamp(panel1FractionResult.Value, 0, 1);
                        SetPanelSizes(fraction);
                    }
                }
            }
        }

        if (ShowDetails != _internalShowDetails || (ShowDetails && viewportChanged))
        {
            await RaiseOnResizeAsync();
        }

        // Bind visibility to internal bool that is set after reading from local store.
        // This is required because we only want to show details after resolving size and orientation
        // to avoid a flash of content in the wrong location.
        _internalShowDetails = ShowDetails;
    }

    private async Task RaiseOnResizeAsync()
    {
        await OnResize.InvokeAsync(new SummaryDetailsSize(Orientation, ShowDetails && ViewportInformation.IsDesktop ? _panel1Fraction : 1));
    }

    private async Task HandleDismissAsync()
    {
        await OnDismiss.InvokeAsync();
    }

    private async Task HandleToggleOrientation()
    {
        if (Orientation == Orientation.Horizontal)
        {
            Orientation = Orientation.Vertical;
        }
        else
        {
            Orientation = Orientation.Horizontal;
        }

        if (RememberOrientation)
        {
            await LocalStore.SetUnprotectedAsync(GetOrientationStorageKey(), Orientation);
        }

        if (RememberSize)
        {
            var panel1FractionResult = await LocalStore.GetUnprotectedAsync<float>(GetSizeStorageKey());
            if (panel1FractionResult.Success)
            {
                var fraction = Math.Clamp(panel1FractionResult.Value, 0, 1);
                SetPanelSizes(fraction);
            }
            else
            {
                ResetPanelSizes();
            }
        }
        else
        {
            ResetPanelSizes();
        }

        await RaiseOnResizeAsync();

        // The FluentMultiSplitter control will render during the async calls above, but with the wrong values.
        // We need to force a re-render to get the correct values.
        StateHasChanged();
    }

    private async Task HandleSplitterResize(FluentMultiSplitterResizeEventArgs args)
    {
        if (args.PaneIndex != 0)
        {
            return;
        }

        var panel1Fraction = (float)(args.NewSize / 100);

        SetPanelSizes(panel1Fraction);

        if (RememberSize)
        {
            await SaveSizeToStorage(panel1Fraction);
        }

        await RaiseOnResizeAsync();
    }

    private async Task SaveSizeToStorage(float panel1Fraction)
    {
        await LocalStore.SetUnprotectedAsync(GetSizeStorageKey(), Math.Round(panel1Fraction, 3));
    }

    private void ResetPanelSizes()
    {
        _panel1Fraction = 0.5f;
        _panel1Size = "50%";
        _panel2Size = "50%";
    }

    private void SetPanelSizes(float panel1Fraction)
    {
        _panel1Fraction = Math.Clamp(panel1Fraction, 0, 1);

        // These need to not use culture-specific formatting because it needs to be a valid CSS value
        _panel1Size = string.Create(CultureInfo.InvariantCulture, $"{_panel1Fraction * 100:F2}%");
        _panel2Size = string.Create(CultureInfo.InvariantCulture, $"{(1 - _panel1Fraction) * 100:F2}%");
    }

    public IReadOnlySet<AspireKeyboardShortcut> SubscribedShortcuts { get; } = new HashSet<AspireKeyboardShortcut>
    {
        AspireKeyboardShortcut.ToggleOrientation,
        AspireKeyboardShortcut.ClosePanel,
        AspireKeyboardShortcut.ResetPanelSize,
        AspireKeyboardShortcut.IncreasePanelSize,
        AspireKeyboardShortcut.DecreasePanelSize
    };

    public async Task OnPageKeyDownAsync(AspireKeyboardShortcut shortcut)
    {
        if (_splitterRef is null)
        {
            return;
        }

        if (shortcut is AspireKeyboardShortcut.ToggleOrientation)
        {
            await HandleToggleOrientation();
            return;
        }

        if (shortcut is AspireKeyboardShortcut.ClosePanel)
        {
            if (SelectedValue is not null)
            {
                await HandleDismissAsync();
                await InvokeAsync(StateHasChanged);
            }

            return;
        }

        var hasChanged = false;

        if (shortcut is AspireKeyboardShortcut.ResetPanelSize)
        {
            ResetPanelSizes();
            hasChanged = true;
        }

        if (shortcut is AspireKeyboardShortcut.IncreasePanelSize)
        {
            SetPanelSizes(_panel1Fraction - 0.05f);
            hasChanged = true;
        }
        else if (shortcut is AspireKeyboardShortcut.DecreasePanelSize)
        {
            SetPanelSizes(_panel1Fraction + 0.05f);
            hasChanged = true;
        }

        if (!hasChanged)
        {
            return;
        }

        await SaveSizeToStorage(_panel1Fraction);
        await InvokeAsync(async () =>
        {
            await RaiseOnResizeAsync();

            StateHasChanged();
        });

        return;
    }

    private string GetSizeStorageKey()
    {
        return BrowserStorageKeys.SplitterSizeKey(GetStorageViewKey(), Orientation);
    }

    private string GetOrientationStorageKey()
    {
        return BrowserStorageKeys.SplitterOrientationKey(GetStorageViewKey());
    }

    private string GetStorageViewKey() => ViewKey ?? NavigationManager.ToBaseRelativePath(NavigationManager.Uri);

    public void Dispose()
    {
        ShortcutManager.RemoveGlobalKeydownListener(this);
    }
}
