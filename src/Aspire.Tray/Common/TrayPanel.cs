// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using static Aspire.Tray.TrayPanelLayout;

namespace Aspire.Tray;

/// <summary>
/// Owns the flyout's pointer, keyboard, scrolling, and action state. The platform hosts forward
/// input and draw the scene produced by <see cref="TrayPanelLayout"/>.
/// </summary>
/// <remarks>
/// Not thread-safe: hosts call it from their UI thread only.
/// </remarks>
internal sealed class TrayPanel
{
    private const double ScrollbarHitAreaWidth = 12;

    private TrayViewState _state;
    private TrayViewState? _pendingState;
    // The control of an open card that was visible before a state update, and where it was.
    // The card is only scrolled back into view when the update moved that control.
    private (PanelTargetKey Key, double Y)? _interactionAnchor;
    private TrayPanelPalette _palette;
    private TrayPanelScene? _scene;
    private double _maxHeight = DefaultMaxHeight;
    private double _scroll;
    private double? _scrollDragPointerOffset;
    private double _contentHeight;
    private PanelRect _viewport;
    private Scrollbar? _scrollbar;
    private (double X, double Y)? _pointer;
    private PanelTargetKey? _hover;
    private PanelTargetKey? _pressed;
    private PanelTargetKey? _focus;
    private bool _focusVisible;
    private bool? _recentExpanded;
    private readonly HashSet<(PanelSection Section, TrayApplicationKey Application)> _expandedApplications = [];
    // The groups laid out last time, to tell a group that just formed from one the user collapsed.
    private HashSet<(PanelSection Section, TrayApplicationKey Application)> _applicationGroups = [];
    private PanelConfirmation? _confirm;
    private PanelSettings? _settings;
    private (PanelSection Section, AppHostId Host)? _actions;
    private bool _openInExpanded;
    private IReadOnlyList<string> _openInApplications = [];
    private string _fileManagerName = "Finder";
    private string _quitVerb = "Quit";
    private double _listScroll;

    public TrayPanel(TrayViewState state, TrayPanelPalette palette)
    {
        _state = state;
        _palette = palette;
    }

    public TrayViewState State => _state;

    public TrayPanelPalette Palette
    {
        get => _palette;
        set
        {
            if (_palette != value)
            {
                _palette = value;
                _scene = null;
            }
        }
    }

    /// <summary>The tallest the panel may be, usually the work area height minus a margin. The header and footer remain visible when less space is available than a full row requires.</summary>
    public double MaxHeight
    {
        get => _maxHeight;
        set
        {
            value = Math.Max(HeaderHeight + FooterHeight, value);
            if (_maxHeight != value)
            {
                _maxHeight = value;
                _scene = null;
            }
        }
    }

    public TrayPanelScene Scene => _scene ??= Build();

    /// <summary>The scrolled list area in panel coordinates.</summary>
    public PanelRect Viewport
    {
        get
        {
            _ = Scene;
            return _viewport;
        }
    }

    public double ScrollOffset
    {
        get
        {
            _ = Scene;
            return _scroll;
        }
    }

    public PanelTargetKey? FocusedTarget => _focus;

    public bool IsRecentExpanded => _recentExpanded ?? _state.AppHosts.Count == 0;

    /// <summary>The inline confirmation being shown, if any.</summary>
    public PanelConfirmKind? Confirmation => _confirm?.Kind;

    /// <summary>Whether the panel shows its Settings view instead of the AppHost list.</summary>
    public bool IsSettingsOpen => _settings is not null;

    /// <summary>The row whose action list is open, if any.</summary>
    public (PanelSection Section, AppHostId Host)? ActionsRow => _actions;

    /// <summary>
    /// The installed applications a row's action list offers to open the AppHost folder in, in
    /// display order. The host discovers them; each one becomes an "Open in" item.
    /// </summary>
    public IReadOnlyList<string> OpenInApplications
    {
        get => _openInApplications;
        set
        {
            if (!_openInApplications.SequenceEqual(value))
            {
                _openInApplications = [.. value];
                _scene = null;
            }
        }
    }

    /// <summary>The platform's file manager, for the "Show in …" item: "Finder" or "File Explorer".</summary>
    public string FileManagerName
    {
        get => _fileManagerName;
        set
        {
            if (_fileManagerName != value)
            {
                _fileManagerName = value;
                _scene = null;
            }
        }
    }

    /// <summary>
    /// The verb for leaving the tray app. All platforms use "Quit".
    /// </summary>
    public string QuitVerb
    {
        get => _quitVerb;
        set
        {
            if (_quitVerb != value)
            {
                _quitVerb = value;
                _scene = null;
            }
        }
    }

    /// <summary>
    /// Shows the keyboard focus on the first control, for a panel opened from the keyboard or by a
    /// screen reader, so the user can see where Tab and the arrow keys start.
    /// </summary>
    public PanelResponse FocusFirst()
        => FocusAt(Scene.Targets.Where(target => target.Enabled && IsPrimary(target.Kind)).ToList(), 0);

    /// <summary>
    /// Switches to the Settings view, or refreshes it when it is already open. Focus starts on
    /// the back arrow so Enter or Escape returns to the list.
    /// </summary>
    public PanelResponse ShowSettings(PanelSettings settings)
    {
        if (_settings is null)
        {
            _confirm = null;
            _actions = null;
            _listScroll = _scroll;
            _scroll = 0;
            _focus = new(PanelTargetKind.Back, PanelSection.None, null);
        }
        _settings = settings;
        RefreshHover();
        return PanelResponse.Changed;
    }

    /// <summary>Refreshes the Settings view after a toggle was applied; ignored when it is closed.</summary>
    public PanelResponse UpdateSettings(PanelSettings settings)
    {
        if (_settings is null)
        {
            return PanelResponse.None;
        }
        _settings = settings;
        _scene = null;
        return PanelResponse.Changed;
    }

    /// <summary>
    /// Replaces a recent row with a prompt to remove it, after the host found its source file
    /// missing on Start. Confirming returns <see cref="PanelActionKind.RemoveRecent"/>.
    /// </summary>
    public PanelResponse ConfirmRemoveMissing(AppHostMenuItem host)
    {
        _settings = null;
        _actions = null;
        _recentExpanded = true;
        BeginConfirm(new(PanelConfirmKind.RemoveMissing, PanelSection.Recent, host));
        RefreshHover();
        return PanelResponse.Changed;
    }

    /// <summary>
    /// Replaces the state. While a press or scrollbar drag is in progress the update is deferred
    /// until release, so the content under the pointer cannot move during the interaction.
    /// </summary>
    public bool Update(TrayViewState state)
    {
        if (_pressed is not null || _scrollDragPointerOffset is not null)
        {
            _pendingState = state;
            return false;
        }
        _interactionAnchor = GetInteractionAnchor();
        _state = state;
        _scene = null;
        return true;
    }

    /// <summary>Clears transient interaction state when the panel is shown again.</summary>
    public void Reset()
    {
        if (_pendingState is not null)
        {
            _state = _pendingState;
            _pendingState = null;
        }
        _pointer = null;
        _hover = null;
        _pressed = null;
        _scrollDragPointerOffset = null;
        _focus = null;
        _focusVisible = false;
        _scroll = 0;
        _listScroll = 0;
        _confirm = null;
        _actions = null;
        _openInExpanded = false;
        _settings = null;
        _interactionAnchor = null;
        _scene = null;
    }

    /// <summary>
    /// Activates a target the way a click would, for a screen reader's press (AXPress, UIA Invoke
    /// or Toggle). The target also takes keyboard focus, so a follow-up key press continues from it.
    /// </summary>
    public PanelResponse Invoke(PanelTargetKey key)
    {
        var target = Scene.Targets.FirstOrDefault(target => target.Key == key);
        if (target is not { Enabled: true })
        {
            return PanelResponse.None;
        }
        _focus = key;
        var action = Activate(target);
        if (_pendingState is not null)
        {
            _interactionAnchor = GetInteractionAnchor();
            _state = _pendingState;
            _pendingState = null;
        }
        _scene = null;
        return new(true, action);
    }

    /// <summary>
    /// Moves keyboard focus to a target when a screen reader sets focus on its element, and
    /// scrolls it into view like arrow keys do.
    /// </summary>
    public PanelResponse Focus(PanelTargetKey key)
    {
        var targets = Scene.Targets.Where(target => target.Enabled).ToList();
        var index = targets.FindIndex(target => target.Key == key);
        return index < 0 || _focus == key ? PanelResponse.None : FocusAt(targets, index);
    }

    public PanelHitTarget? HitTest(double x, double y)
    {
        var targets = Scene.Targets;
        // Later targets sit on top: row buttons are added after their row.
        for (var i = targets.Count - 1; i >= 0; i--)
        {
            if (targets[i].HitBounds.Contains(x, y))
            {
                return targets[i];
            }
        }
        return null;
    }

    public PanelResponse PointerMoved(double x, double y)
    {
        _pointer = (x, y);
        _ = Scene;
        if (_scrollDragPointerOffset is { } pointerOffset)
        {
            return MoveScrollbarThumb(y, pointerOffset);
        }
        return SetHover(HitTest(x, y)?.Key);
    }

    public PanelResponse PointerLeft()
    {
        _pointer = null;
        return SetHover(null);
    }

    public PanelResponse PointerDown(double x, double y)
    {
        _pointer = (x, y);
        _ = Scene;
        _scrollDragPointerOffset = null;
        if (_scrollbar is { } bar && x >= Width - ScrollbarHitAreaWidth && x <= Width
            && y >= bar.TrackTop && y <= bar.TrackTop + bar.TrackHeight)
        {
            _pressed = null;
            _hover = null;
            _focusVisible = false;
            _scene = null;
            if (y >= bar.Thumb.Y && y <= bar.Thumb.Bottom)
            {
                _scrollDragPointerOffset = y - bar.Thumb.Y;
            }
            else
            {
                SetScrollOffset(_scroll + (y < bar.Thumb.Y ? -_viewport.Height : _viewport.Height));
            }
            return PanelResponse.Changed;
        }

        var target = HitTest(x, y);
        _hover = target?.Key;
        _pressed = target is { Enabled: true } ? target.Key : null;
        _focusVisible = false;
        _scene = null;
        return PanelResponse.Changed;
    }

    public PanelResponse PointerUp(double x, double y)
    {
        _pointer = (x, y);
        _ = Scene;
        var wasDraggingScrollbar = false;
        if (_scrollDragPointerOffset is { } pointerOffset)
        {
            MoveScrollbarThumb(y, pointerOffset);
            _scrollDragPointerOffset = null;
            wasDraggingScrollbar = true;
        }
        var target = HitTest(x, y);
        var action = !wasDraggingScrollbar && _pressed is { } pressed && target is { Enabled: true } && target.Key == pressed
            ? Activate(target)
            : null;
        _pressed = null;
        if (_pendingState is not null)
        {
            _interactionAnchor = GetInteractionAnchor();
            _state = _pendingState;
            _pendingState = null;
        }
        _scene = null;
        // Hit test again: a deferred state update or a toggled section may have moved rows.
        _hover = HitTest(x, y)?.Key;
        _scene = null;
        return new(true, action);
    }

    /// <summary>
    /// A right-click (or Control-click on macOS) on a row, or on one of its buttons, opens that row's
    /// action list, the panel's stand-in for a context menu, as if its More button were clicked.
    /// Anywhere else it does nothing. It never runs an action itself.
    /// </summary>
    public PanelResponse SecondaryClick(double x, double y)
    {
        // A secondary click must not apply a deferred update while the scrollbar is still being dragged.
        if (_scrollDragPointerOffset is not null)
        {
            return PanelResponse.None;
        }
        _pointer = (x, y);
        if (HitTest(x, y) is not { Host: not null } target
            || target.Kind is not (PanelTargetKind.Row or PanelTargetKind.Dashboard or PanelTargetKind.Stop
                or PanelTargetKind.Start or PanelTargetKind.More))
        {
            return PanelResponse.None;
        }
        var more = target.Key with { Kind = PanelTargetKind.More };
        if (_actions != (more.Section, more.Host!.Value))
        {
            _confirm = null;
            ToggleActions(more);
        }
        // Focus the More button, as a click on it would, so Down moves into the list and Escape
        // returns focus there.
        _focus = more;
        _pressed = null;
        if (_pendingState is not null)
        {
            _interactionAnchor = GetInteractionAnchor();
            _state = _pendingState;
            _pendingState = null;
        }
        _scene = null;
        _hover = HitTest(x, y)?.Key;
        _scene = null;
        return PanelResponse.Changed;
    }

    /// <summary>
    /// Scrolls the list by <paramref name="deltaY"/> DIPs. A positive delta reveals content above,
    /// matching both NSEvent.scrollingDeltaY and a positive WM_MOUSEWHEEL delta (wheel pushed away).
    /// </summary>
    public PanelResponse Scroll(double deltaY)
    {
        return SetScrollOffset(ScrollOffset - deltaY);
    }

    private PanelResponse SetScrollOffset(double scroll)
    {
        var before = ScrollOffset;
        _scroll = Math.Clamp(scroll, 0, Math.Max(0, _contentHeight - _viewport.Height));
        if (_scroll == before)
        {
            return PanelResponse.None;
        }
        _scene = null;
        if (_pointer is { } pointer)
        {
            _hover = HitTest(pointer.X, pointer.Y)?.Key;
            _scene = null;
        }
        return PanelResponse.Changed;
    }

    private PanelResponse MoveScrollbarThumb(double y, double pointerOffset)
    {
        if (_scrollbar is not { TrackTravel: > 0 } bar)
        {
            return PanelResponse.None;
        }

        var thumbTop = Math.Clamp(y - pointerOffset, bar.TrackTop, bar.TrackTop + bar.TrackTravel);
        return SetScrollOffset((thumbTop - bar.TrackTop) / bar.TrackTravel * bar.ScrollRange);
    }

    public PanelResponse Key(PanelKey key)
    {
        switch (key)
        {
            case PanelKey.Escape:
                // Escape steps back one level: out of a confirmation or an action list, then
                // out of Settings, and only then closes the panel.
                if (_confirm is not null)
                {
                    CancelConfirm();
                    return PanelResponse.Changed;
                }
                if (_actions is { } open && _openInExpanded)
                {
                    // Out of the "Open in" applications first, back to the item that showed them.
                    _openInExpanded = false;
                    _focus = new(PanelTargetKind.OpenInMenu, open.Section, open.Host);
                    _scene = null;
                    return PanelResponse.Changed;
                }
                if (_actions is not null)
                {
                    CloseActions(returnFocus: true);
                    return PanelResponse.Changed;
                }
                if (_settings is not null)
                {
                    CloseSettings();
                    return PanelResponse.Changed;
                }
                return new(false, new PanelAction(PanelActionKind.Close));
            case PanelKey.Enter or PanelKey.Space:
                var focused = Scene.Targets.FirstOrDefault(target => target.Key == _focus);
                if (focused is not { Enabled: true })
                {
                    return PanelResponse.None;
                }
                var action = Activate(focused);
                _scene = null;
                return new(true, action);
            case PanelKey.Tab or PanelKey.ShiftTab:
                return MoveFocus(Scene.Targets.Where(target => target.Enabled).ToList(), key == PanelKey.Tab ? 1 : -1, wrap: true);
            default:
                var primary = Scene.Targets.Where(target => target.Enabled && IsPrimary(target.Kind)).ToList();
                return key switch
                {
                    PanelKey.Home => FocusAt(primary, 0),
                    PanelKey.End => FocusAt(primary, primary.Count - 1),
                    _ => MoveFocus(primary, key == PanelKey.Down ? 1 : -1, wrap: false)
                };
        }
    }

    private static bool IsPrimary(PanelTargetKind kind)
        => kind is PanelTargetKind.Row or PanelTargetKind.ToggleApplication or PanelTargetKind.ToggleRecent or PanelTargetKind.Documentation
            or PanelTargetKind.Settings or PanelTargetKind.Quit or PanelTargetKind.ConfirmCancel or PanelTargetKind.Back
            or PanelTargetKind.LaunchAtSignIn || IsActionItem(kind);

    private static bool IsConfirmTarget(PanelTargetKind kind)
        => kind is PanelTargetKind.ConfirmCancel or PanelTargetKind.ConfirmAccept;

    /// <summary>The items of a row's action list.</summary>
    private static bool IsActionItem(PanelTargetKind kind)
        => kind is PanelTargetKind.OpenInMenu or PanelTargetKind.OpenIn or PanelTargetKind.ShowInFolder or PanelTargetKind.CopyPath
            or PanelTargetKind.TogglePin or PanelTargetKind.RemoveRecent;

    /// <summary>
    /// Opens the action list of a row under it, or closes it when it is already open. The list
    /// takes the place of the native context menu: Open in, Show in Finder or File Explorer,
    /// Copy path, Pin or Unpin, and Remove for a recent row.
    /// </summary>
    private void ToggleActions(PanelTargetKey row)
    {
        if (_actions == (row.Section, row.Host!.Value))
        {
            CloseActions(returnFocus: true);
            return;
        }
        _confirm = null;
        _actions = (row.Section, row.Host!.Value);
        _openInExpanded = false;
        _scene = null;
        // Focus stays on the button that opened it: Down moves into the list.
        RevealActions(row);
    }

    /// <summary>
    /// Scrolls an action list that is below the fold into view, after it opened or grew, without
    /// ever scrolling its row out of view.
    /// </summary>
    private void RevealActions(PanelTargetKey row)
    {
        var items = Scene.Targets.Where(target => IsActionItem(target.Kind)).ToList();
        if (items.Count > 0)
        {
            var bottom = items.Max(target => target.Bounds.Bottom) + ActionListPadding;
            var top = Scene.Targets.FirstOrDefault(target => target.Key == row with { Kind = PanelTargetKind.Row, Item = 0 })?.Bounds.Y ?? bottom;
            if (bottom > _viewport.Bottom)
            {
                _scroll += Math.Min(bottom - _viewport.Bottom, Math.Max(0, top - _viewport.Y));
            }
            _scene = null;
        }
    }

    private void CloseActions(bool returnFocus)
    {
        if (_actions is not { } actions)
        {
            return;
        }
        _actions = null;
        _openInExpanded = false;
        if (returnFocus)
        {
            // Return focus to the button that opened the list.
            _focus = new(PanelTargetKind.More, actions.Section, actions.Host);
        }
        _scene = null;
    }

    private void BeginConfirm(PanelConfirmation confirm)
    {
        _confirm = confirm;
        _actions = null;
        // Focus starts on Cancel, so Enter or Space right after the click never confirms.
        _focus = new(PanelTargetKind.ConfirmCancel, confirm.Section, confirm.Host?.Id);
        _scene = null;

        // The strip is taller than the row it replaces and may be below the fold (a recent row
        // reached by scrolling), so scroll the whole strip into view.
        var buttons = Scene.Targets.Where(target => IsConfirmTarget(target.Kind)).ToList();
        if (buttons.Count > 0)
        {
            var bottom = buttons.Max(target => target.Bounds.Bottom) + 14;
            var top = bottom - ConfirmHeight;
            if (bottom > _viewport.Bottom)
            {
                _scroll += bottom - _viewport.Bottom;
            }
            if (top < _viewport.Y)
            {
                _scroll -= _viewport.Y - top;
            }
            _scene = null;
        }
    }

    private void CancelConfirm()
    {
        if (_confirm is not { } confirm)
        {
            return;
        }
        _confirm = null;
        // Return focus to the control that opened the confirmation.
        _focus = confirm.Kind switch
        {
            PanelConfirmKind.ClearRecent => new(PanelTargetKind.ClearRecent, confirm.Section, null),
            _ => new(PanelTargetKind.Start, confirm.Section, confirm.Host?.Id)
        };
        _scene = null;
    }

    private void CloseSettings()
    {
        _settings = null;
        _scroll = _listScroll;
        _focus = new(PanelTargetKind.Settings, PanelSection.None, null);
        RefreshHover();
    }

    /// <summary>Hit tests the pointer again after the layout changed under it.</summary>
    private void RefreshHover()
    {
        _scene = null;
        if (_pointer is { } pointer)
        {
            _hover = HitTest(pointer.X, pointer.Y)?.Key;
            _scene = null;
        }
    }

    private PanelResponse MoveFocus(List<PanelHitTarget> order, int step, bool wrap)
    {
        if (order.Count == 0)
        {
            return PanelResponse.None;
        }
        var index = order.FindIndex(target => target.Key == _focus);
        if (index < 0 && _focus is { Host: not null } current)
        {
            // Up and Down from an inline button continue from that button's row.
            index = order.FindIndex(target => target.Kind == PanelTargetKind.Row && target.Key.Host == current.Host
                && target.Key.Section == current.Section);
        }
        var next = index < 0
            ? (step > 0 ? 0 : order.Count - 1)
            : wrap ? (index + step + order.Count) % order.Count : Math.Clamp(index + step, 0, order.Count - 1);
        return FocusAt(order, next);
    }

    private PanelResponse FocusAt(List<PanelHitTarget> order, int index)
    {
        if (index < 0 || index >= order.Count)
        {
            return PanelResponse.None;
        }
        var target = order[index];
        _focus = target.Key;
        _focusVisible = true;
        if (IsChrome(target.Kind))
        {
            // Header and footer buttons never scroll.
        }
        else if (target.Bounds.Y < _viewport.Y)
        {
            _scroll -= _viewport.Y - target.Bounds.Y;
        }
        else if (target.Bounds.Bottom > _viewport.Bottom)
        {
            _scroll += target.Bounds.Bottom - _viewport.Bottom;
        }
        _scene = null;
        return PanelResponse.Changed;
    }

    private PanelResponse SetHover(PanelTargetKey? key)
    {
        if (_hover == key)
        {
            return PanelResponse.None;
        }
        _hover = key;
        _focusVisible = false;
        _scene = null;
        return PanelResponse.Changed;
    }

    private PanelAction? Activate(PanelHitTarget target)
    {
        var host = target.Host;
        var recent = target.Key.Section == PanelSection.Recent;
        if (_confirm is not null && !IsConfirmTarget(target.Kind))
        {
            // Acting on anything else abandons the pending confirmation.
            _confirm = null;
            _scene = null;
        }
        if (_actions is not null && target.Kind is not (PanelTargetKind.More or PanelTargetKind.Row) && !IsActionItem(target.Kind))
        {
            // Likewise, acting on anything but the list (or the button that toggles it) closes it.
            CloseActions(returnFocus: false);
        }
        switch (target.Kind)
        {
            case PanelTargetKind.ToggleApplication when target.Key.Application is { } application:
                var applicationKey = (target.Key.Section, application);
                if (!_expandedApplications.Add(applicationKey))
                {
                    _expandedApplications.Remove(applicationKey);
                }
                _scene = null;
                return null;
            // Clicking the row opens the dashboard, the same as its "Open dashboard" button, because
            // that is what people reach for most. A row without a dashboard (stopped, starting or
            // stopping) does nothing, and stays a target so hover and keyboard focus reveal its buttons.
            case PanelTargetKind.Row when host is { CanOpenDashboard: true }:
                CloseActions(returnFocus: false);
                return new(PanelActionKind.OpenDashboard, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.Row:
                return null;
            case PanelTargetKind.Dashboard:
                return new(PanelActionKind.OpenDashboard, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.More:
                ToggleActions(target.Key);
                return null;
            case PanelTargetKind.Stop:
                return new(PanelActionKind.Stop, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.Start:
                return new(PanelActionKind.Start, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.OpenInMenu:
                // Show or hide the applications under "Open in", keeping the list open.
                _openInExpanded = !_openInExpanded;
                _scene = null;
                RevealActions(target.Key);
                return null;
            case PanelTargetKind.OpenIn:
                CloseActions(returnFocus: true);
                return new(PanelActionKind.OpenIn, host, target.Bounds)
                {
                    Recent = recent,
                    Application = target.Key.Item < _openInApplications.Count ? _openInApplications[target.Key.Item] : null
                };
            case PanelTargetKind.ShowInFolder:
                CloseActions(returnFocus: true);
                return new(PanelActionKind.ShowInFolder, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.CopyPath:
                CloseActions(returnFocus: true);
                return new(PanelActionKind.CopyPath, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.TogglePin:
                CloseActions(returnFocus: true);
                return new(PanelActionKind.TogglePin, host, target.Bounds) { Recent = recent };
            case PanelTargetKind.RemoveRecent:
                CloseActions(returnFocus: false);
                return new(PanelActionKind.RemoveRecent, host, target.Bounds) { Recent = true };
            case PanelTargetKind.ToggleRecent:
                _recentExpanded = !IsRecentExpanded;
                _scene = null;
                return new(PanelActionKind.ToggleRecent, Anchor: target.Bounds);
            case PanelTargetKind.ClearRecent:
                BeginConfirm(new(PanelConfirmKind.ClearRecent, PanelSection.Recent, null));
                return null;
            case PanelTargetKind.ConfirmCancel:
                CancelConfirm();
                return null;
            case PanelTargetKind.ConfirmAccept when _confirm is { } confirmed:
                _confirm = null;
                _scene = null;
                return confirmed.Kind switch
                {
                    PanelConfirmKind.ClearRecent => new(PanelActionKind.ClearRecent, Anchor: target.Bounds),
                    _ => new(PanelActionKind.RemoveRecent, host, target.Bounds) { Recent = true }
                };
            case PanelTargetKind.Back:
            case PanelTargetKind.Settings when _settings is not null:
                CloseSettings();
                return null;
            case PanelTargetKind.LaunchAtSignIn:
                return new(PanelActionKind.SetLaunchAtSignIn, Anchor: target.Bounds) { Enabled = _settings?.Startup?.Enabled != true };
            case PanelTargetKind.Documentation:
                return new(PanelActionKind.Documentation, Anchor: target.Bounds);
            case PanelTargetKind.Settings:
                return new(PanelActionKind.Settings, Anchor: target.Bounds);
            case PanelTargetKind.Quit:
                return new(PanelActionKind.Quit, Anchor: target.Bounds);
            default:
                return null;
        }
    }

    private (PanelTargetKey Key, double Y)? GetInteractionAnchor()
    {
        if (_actions is null && _confirm is null)
        {
            return null;
        }
        // Preserve visible interactions, but do not undo an intentional scroll away from
        // the card every time a discovery heartbeat updates health.
        var controls = Scene.Targets.Where(IsActiveInteractionTarget).ToArray();
        var anchor = _focus is null
            ? controls.FirstOrDefault(target => _viewport.Contains(target.Bounds))
            : controls.FirstOrDefault(target => target.Key == _focus && _viewport.Contains(target.Bounds));
        return anchor is null ? null : (anchor.Key, anchor.Bounds.Y);
    }

    private bool IsActiveInteractionTarget(PanelHitTarget target)
        => _confirm is { } confirm
            ? IsConfirmTarget(target.Kind) && target.Key.Section == confirm.Section && target.Key.Host == confirm.Host?.Id
            : _actions is { } actions && target.Key.Section == actions.Section && target.Key.Host == actions.Host
                && (IsActionItem(target.Kind) || target.Kind is PanelTargetKind.Row or PanelTargetKind.More);

    private TrayPanelScene Build()
    {
        if (_settings is null)
        {
            RevalidateConfirm();
            RevalidateActions();
            RevalidateExpandedApplications();
        }

        var layout = TrayPanelLayout.Build(new(_state, _palette, _maxHeight, _scroll, _hover, _pressed,
            _focusVisible ? _focus : null, IsRecentExpanded, _expandedApplications, _confirm, _settings, _actions, _openInExpanded,
            _openInApplications, _fileManagerName, _quitVerb));
        _viewport = layout.Viewport;
        _scroll = layout.ScrollOffset;
        _contentHeight = layout.ContentHeight;
        _scrollbar = layout.Scrollbar;
        var targets = layout.Scene.Targets;
        if (_interactionAnchor is { } anchor)
        {
            _interactionAnchor = null;
            var controls = targets.Where(IsActiveInteractionTarget).ToArray();
            // A card the user scrolled partly out of view stays where they left it while it
            // does not move: health and Git refreshes arrive every few seconds, and revealing
            // the whole card on each would undo the scroll. Only an update that displaced the
            // card, such as a group header inserted above it, is corrected.
            var displaced = controls.FirstOrDefault(target => target.Key == anchor.Key) is not { } current
                || Math.Abs(current.Bounds.Y - anchor.Y) > 0.5;
            if (controls.Length > 0 && displaced)
            {
                // Inserting a group header can move a focused card below the fold. Prefer
                // the whole card's controls, or the focused control if the card cannot fit.
                var top = controls.Min(target => target.Bounds.Y) - 4;
                var bottom = controls.Max(target => target.Bounds.Bottom) + 4;
                if (bottom - top > _viewport.Height)
                {
                    var control = controls.FirstOrDefault(target => target.Key == _focus) ?? controls[0];
                    top = control.Bounds.Y - 4;
                    bottom = control.Bounds.Bottom + 4;
                }
                var scroll = _scroll + (bottom > _viewport.Bottom ? bottom - _viewport.Bottom
                    : top < _viewport.Y ? top - _viewport.Y : 0);
                scroll = Math.Clamp(scroll, 0, Math.Max(0, _contentHeight - _viewport.Height));
                if (scroll != _scroll)
                {
                    // Lay out again at the new offset; the anchor is already cleared, so this runs once.
                    _scroll = scroll;
                    return Build();
                }
            }
        }

        // Forget hover and focus on targets that disappeared, such as a row that was removed.
        if (_focus is { } focus && !targets.Any(target => target.Key == focus))
        {
            _focus = null;
            _focusVisible = false;
        }
        if (_hover is { } hover && !targets.Any(target => target.Key == hover))
        {
            _hover = null;
        }
        return layout.Scene;
    }

    /// <summary>
    /// Brings the expanded application groups in line with the current AppHosts before layout,
    /// so laying out the list only reads <see cref="_expandedApplications"/>.
    /// </summary>
    private void RevalidateExpandedApplications()
    {
        var groups = new HashSet<(PanelSection Section, TrayApplicationKey Application)>();
        var applications = new HashSet<(PanelSection Section, TrayApplicationKey Application)>();
        AddGroups(PanelSection.Running, _state.AppHosts.Where(host => host.Id.AppHostPid != 0).ToList());
        AddGroups(PanelSection.Pinned, _state.AppHosts.Where(host => host.Id.AppHostPid == 0).ToList());
        // Recent groups are kept while the section is collapsed, so expanding the section again
        // restores the groups the user had open.
        AddGroups(PanelSection.Recent, _state.RecentAppHosts);

        // Forget applications that left the section (their AppHosts stopped or were removed).
        // Otherwise the set only grows over a long tray session, and an application that
        // reappears later would open expanded unexpectedly. One that merely shrank to a single
        // instance is kept: restarting a worktree's AppHost removes it for a moment, and the
        // group must come back expanded when the new process appears.
        _expandedApplications.IntersectWith(applications);
        _applicationGroups = groups;

        void AddGroups(PanelSection section, IReadOnlyList<AppHostMenuItem> hosts)
        {
            foreach (var application in TrayAppHostGroup.Create(hosts))
            {
                if (application.Key is not { } applicationKey)
                {
                    continue;
                }
                var key = (section, applicationKey);
                applications.Add(key);
                if (!application.IsGroup)
                {
                    continue;
                }
                groups.Add(key);
                // Discovery can turn a singleton with an open interaction into a group. Expand it
                // so the card stays visible, including asynchronous missing-file confirmations.
                if (application.Hosts.Any(host => _actions == (section, host.Id)
                    || (_confirm is { Kind: PanelConfirmKind.RemoveMissing } confirm
                        && confirm.Section == section && confirm.Host?.Id == host.Id)))
                {
                    _expandedApplications.Add(key);
                }
                // Likewise for a standalone row holding keyboard focus, on the row or one of its
                // buttons: a collapsed group would hide it and drop the focus. Only a group that
                // just formed qualifies, because collapsing a group with the pointer leaves the
                // focus on a child until the next layout, and that must not reopen it.
                if (!_applicationGroups.Contains(key) && _focus is { Host: { } focused } focus && focus.Section == section
                    && application.Hosts.Any(host => host.Id == focused))
                {
                    _expandedApplications.Add(key);
                }
            }
        }
    }

    /// <summary>
    /// Drops a confirmation whose subject went away (the AppHost stopped, or the recent list was
    /// cleared elsewhere) and picks up the subject's latest state for the strip's text.
    /// </summary>
    private void RevalidateConfirm()
    {
        if (_confirm is not { } confirm)
        {
            return;
        }
        var current = confirm.Kind switch
        {
            PanelConfirmKind.RemoveMissing => _state.RecentAppHosts.FirstOrDefault(host => host.Id == confirm.Host!.Id),
            _ => null
        };
        var valid = confirm.Kind == PanelConfirmKind.ClearRecent ? _state.CanClearRecent : current is not null;
        if (!valid)
        {
            CancelConfirm();
        }
        else if (current is not null)
        {
            _confirm = confirm with { Host = current };
        }
    }

    /// <summary>Closes an action list whose row went away, such as an AppHost that stopped.</summary>
    private void RevalidateActions()
    {
        if (_actions is not { } actions)
        {
            return;
        }
        var hosts = actions.Section switch
        {
            PanelSection.Running => _state.AppHosts.Where(host => host.Id.AppHostPid != 0),
            PanelSection.Pinned => _state.AppHosts.Where(host => host.Id.AppHostPid == 0),
            _ => IsRecentExpanded ? _state.RecentAppHosts : []
        };
        if (!hosts.Any(host => host.Id == actions.Host))
        {
            CloseActions(returnFocus: false);
        }
    }
}
