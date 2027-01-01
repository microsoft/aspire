// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray;

/// <summary>Builds draw commands, hit targets, and accessibility elements from one layout pass.</summary>
internal sealed class TrayPanelLayout
{
    public const double Width = 360;
    public const double CornerRadius = 8;
    public const double HeaderHeight = 44;
    public const double FooterHeight = 44;
    public const double RowHeight = 52;
    public const double SectionHeaderHeight = 28;
    public const double EmptyStateHeight = 132;
    public const double ListTopPadding = 4;
    public const double ListBottomPadding = 8;
    // Icon buttons hug their 16pt glyphs: a 28pt box left 14pt of empty space between neighbouring
    // glyphs, which read as loose padding rather than a group of related actions.
    public const double ButtonSize = 24;
    private const double ButtonGlyphInset = (ButtonSize - 16) / 2;
    // The inline confirmation's text buttons keep the taller height text needs.
    private const double ConfirmButtonHeight = 28;
    public const double DefaultMaxHeight = 600;
    public const double ConfirmHeight = 92;
    public const double SettingsRowHeight = 62;
    public const double AboutHeight = 84;
    public const double ActionItemHeight = 30;

    // The action list is a card under its row: 4 px above and below its items, plus a 6 px gap
    // below the card so it doesn't touch the next row.
    internal const double ActionListPadding = 4;
    private const double ActionListGap = 6;
    private const double ScrollbarInset = 4;
    private const double ScrollbarMinimumThumbHeight = 24;

    // The alignment grid. Everything in the panel lines up on these columns, which the scene
    // also emits as guides (TrayPanelScene.Guides) for tests and screenshot overlays:
    //
    //   8   RowInset: the left edge of row highlights, cards (action lists, confirmations) and
    //       the notice banner; Width - 8 is their right edge.
    //   20  EdgeMargin: the left edge of the leading column (status glyphs, the header logo,
    //       list icons) and of text that has no glyph (section labels, Settings text).
    //   30  LeadingCenter: the center of the leading column's 20-DIP glyphs and 16-DIP icons.
    //   52  TextLeft: where names, titles and item labels start.
    //   78  NestedTextLeft: the labels of items nested under another (the Open in applications),
    //       after their 16-DIP icon at TextLeft and a 10-DIP gap.
    //   330 TrailingCenter: the center of the last trailing button (More, Quit) and of trailing
    //       chevrons, mirroring LeadingCenter.
    //   340 Width - EdgeMargin: the right edge of trailing text and controls that aren't buttons.
    //   342 RowContentRight: the right edge of trailing 24-DIP buttons (TrailingCenter + 12).
    //
    // Vertically, each kind of line has one center: the header and footer bars at 22, a row's
    // glyph and buttons at its middle (26) with its name and detail lines centered at 17 and 35
    // around it, section labels at 16, and action list items at their middle (15).
    public const double RowInset = 8;
    public const double EdgeMargin = 20;
    public const double LeadingCenter = 30;
    public const double TextLeft = 52;
    public const double NestedTextLeft = TextLeft + 26;
    public const double TrailingCenter = Width - LeadingCenter;
    public const double RowContentRight = TrailingCenter + ButtonSize / 2;
    private const double ButtonGap = 2;

    // The banner estimates whether its text needs a second line from an average glyph width
    // for 12 px system UI text, rather than measuring, so both platforms lay it out the same.
    private const double AverageBodyCharacterWidth = 6.4;
    // Keep a compact banner tall enough for its 18-DIP text bounds and 16-DIP icon.
    private const double CompactNoticeMinimumHeight = 20;

    private readonly Input _input;
    // Targets and labels are added in drawing order, which is also the accessibility reading order.
    private readonly List<PanelAccessibleElement> _accessible = [];
    private readonly List<PanelGuide> _guides = [];
    private PanelRect _viewport;

    private TrayPanelLayout(Input input) => _input = input;

    internal static Result Build(Input input) => new TrayPanelLayout(input).Build();

    private Result Build()
    {
        var palette = _input.Palette;
        var state = _input.State;
        var live = state.Discovery == DiscoveryState.Live;
        var commands = new List<PanelCommand>();
        var targets = new List<PanelHitTarget>();

        // Lay out the list first: its height decides the panel height and the scroll range.
        var items = new List<ListItem>();
        var y = ListTopPadding;
        var running = state.AppHosts.Where(host => host.Id.AppHostPid != 0).ToList();
        if (_input.Settings is not null)
        {
            AddSettingsItems();
        }
        else
        {
            if (state.AppHosts.Count == 0)
            {
                Add(ListItemKind.Empty, EmptyStateHeight, PanelSection.None, null);
            }
            AddSection(PanelSection.Running, _input.Sections.Running, expanded: true);
            AddSection(PanelSection.Pinned, _input.Sections.Pinned, expanded: true);
            AddSection(PanelSection.Recent, _input.Sections.Recent, _input.RecentExpanded);
        }
        var contentHeight = y + ListBottomPadding;

        void Add(ListItemKind kind, double height, PanelSection section, AppHostMenuItem? host, PanelTargetKind target = default,
            TrayAppHostGroup? application = null, bool nested = false)
        {
            items.Add(new(kind, y, height, section, host, target, application, nested));
            y += height;
        }

        void AddSection(PanelSection section, IReadOnlyList<TrayAppHostGroup> applications, bool expanded)
        {
            if (applications.Count == 0)
            {
                return;
            }
            // An inline confirmation takes the place of the item it is about, so the list
            // keeps its order and the strip sits exactly where the user clicked.
            if (section == PanelSection.Recent && _input.Confirmation is { Kind: PanelConfirmKind.ClearRecent })
            {
                Add(ListItemKind.Confirm, ConfirmHeight, section, null);
            }
            else
            {
                Add(ListItemKind.SectionHeader, SectionHeaderHeight, section, null);
            }
            if (!expanded)
            {
                return;
            }
            foreach (var application in applications)
            {
                if (application.IsGroup)
                {
                    Add(ListItemKind.Application, RowHeight, section, null, application: application);
                    if (!_input.ExpandedApplications.Contains((section, application.Key!.Value)))
                    {
                        continue;
                    }
                }
                foreach (var host in application.Hosts)
                {
                    var confirming = _input.Confirmation is { Kind: PanelConfirmKind.RemoveMissing } confirm
                        && confirm.Section == section && confirm.Host?.Id == host.Id;
                    Add(confirming ? ListItemKind.Confirm : ListItemKind.Row, confirming ? ConfirmHeight : RowHeight, section, host,
                        nested: application.IsGroup);
                    if (!confirming && _input.ActionsRow == (section, host.Id))
                    {
                        var count = GetRowActions(host, section).Count;
                        Add(ListItemKind.Actions, count * ActionItemHeight + 2 * ActionListPadding + ActionListGap, section, host);
                    }
                }
            }
        }

        void AddSettingsItems()
        {
            Add(ListItemKind.SectionHeader, SectionHeaderHeight, PanelSection.None, null, PanelTargetKind.LaunchAtSignIn);
            Add(ListItemKind.SettingsToggle, SettingsRowHeight, PanelSection.None, null, PanelTargetKind.LaunchAtSignIn);
            Add(ListItemKind.SectionHeader, SectionHeaderHeight, PanelSection.None, null, PanelTargetKind.Documentation);
            Add(ListItemKind.About, AboutHeight, PanelSection.None, null);
        }

        var notice = string.IsNullOrWhiteSpace(state.Notice) ? null : state.Notice.Trim();
        var noticeSingleLine = notice is not null && notice.Length * AverageBodyCharacterWidth <= NoticeTextWidth;
        // The banner sits 8 px below the header bar and 8 px above the list.
        var noticeHeight = notice is null ? 0d : (noticeSingleLine ? 34d : 50d) + 16;
        var availableNoticeHeight = _input.MaxHeight - HeaderHeight - FooterHeight;
        // Keep the notice from consuming the list viewport in a constrained panel.
        var maximumNoticeHeight = availableNoticeHeight - Math.Min(RowHeight, availableNoticeHeight);
        var compactNotice = false;
        if (noticeHeight > maximumNoticeHeight)
        {
            if (!noticeSingleLine && maximumNoticeHeight >= 50)
            {
                noticeSingleLine = true;
                noticeHeight = 50;
            }
            else if (maximumNoticeHeight >= CompactNoticeMinimumHeight)
            {
                noticeSingleLine = true;
                compactNotice = true;
                noticeHeight = maximumNoticeHeight;
            }
            else
            {
                noticeHeight = 0;
            }
        }
        var chrome = HeaderHeight + noticeHeight + FooterHeight;
        var height = Math.Min(_input.MaxHeight, chrome + contentHeight);
        _viewport = new(0, HeaderHeight + noticeHeight, Width, Math.Max(0, height - chrome));
        var scrollOffset = Math.Clamp(_input.ScrollOffset, 0, Math.Max(0, contentHeight - _viewport.Height));
        var listOrigin = _viewport.Y - scrollOffset;

        // Panel background and footer strip. The window itself is transparent (macOS) or
        // rounded by DWM or a region (Windows), so the panel draws its own rounded body.
        var panel = new PanelRect(0, 0, Width, height);
        var footer = new PanelRect(0, height - FooterHeight, Width, FooterHeight);
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(panel, CornerRadius), palette.Background));
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(footer, 0, 0, CornerRadius, CornerRadius), palette.Gutter));
        commands.Add(new FillPathCommand(PanelPath.Rectangle(new(0, footer.Y, Width, 1)), palette.Separator));
        // The header is a bar like the footer: the same height and color, with a separator that
        // mirrors the footer's on its bottom edge.
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(new(0, 0, Width, HeaderHeight), CornerRadius, CornerRadius, 0, 0), palette.Gutter));
        commands.Add(new FillPathCommand(PanelPath.Rectangle(new(0, HeaderHeight - 1, Width, 1)), palette.Separator));

        if (_input.Settings is null)
        {
            AddHeader(commands, state, palette);
        }
        else
        {
            AddSettingsHeader(commands, targets, palette);
        }
        if (notice is not null && noticeHeight > 0)
        {
            AddNotice(commands, notice, noticeSingleLine,
                compactNotice ? noticeHeight : noticeHeight - 16, palette, compactNotice);
        }
        if (scrollOffset > 0 && noticeHeight > 0)
        {
            // Mark the edge only when content is scrolled under the banner; under the header
            // bar, its own separator already does.
            commands.Add(new FillPathCommand(PanelPath.Rectangle(new(0, _viewport.Y, Width, 1)), palette.Separator));
        }

        // Labels are unique inside a group, except that one AppHost can run twice from one checkout.
        var duplicateNames = items.Where(item => item is { Kind: ListItemKind.Row, Section: PanelSection.Running, Nested: false })
            .GroupBy(item => item.Host!.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicatePaths = running.GroupBy(host => host.Id.AppHostPath, TrayAppHostPath.Comparer)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(TrayAppHostPath.Comparer);
        commands.Add(new PushClipCommand(_viewport));
        var hidden = new List<PanelCommand>();
        foreach (var item in items)
        {
            var top = listOrigin + item.Y;
            // Items scrolled out of view are not drawn but keep their targets (with empty hit
            // bounds), so keyboard navigation can reach them and scroll them into view.
            var sink = top + item.Height <= _viewport.Y || top >= _viewport.Bottom ? hidden : commands;
            switch (item.Kind)
            {
                case ListItemKind.Empty:
                    AddEmptyState(sink, state.Discovery, top, palette);
                    break;
                case ListItemKind.SectionHeader when _input.Settings is not null:
                    var general = item.Target == PanelTargetKind.LaunchAtSignIn;
                    var headerBounds = new PanelRect(20, top + 4, 200, 24);
                    sink.Add(new TextCommand(headerBounds, general ? "GENERAL" : "ABOUT", PanelFontRole.Section, palette.TextTertiary));
                    // Screen readers get the title case: some spell out all-caps words letter by letter.
                    AddLabel(general ? "settings.general" : "settings.about", general ? "General" : "About", headerBounds, chrome: false);
                    break;
                case ListItemKind.SectionHeader:
                    AddSectionHeader(sink, targets, item.Section, top, state, palette);
                    break;
                case ListItemKind.Row:
                    AddRow(sink, targets, item.Host!, item.Section, top, live,
                        item.Section == PanelSection.Running && (item.Nested
                            ? duplicatePaths.Contains(item.Host!.Id.AppHostPath) : duplicateNames.Contains(item.Host!.DisplayName)),
                        palette, item.Nested);
                    break;
                case ListItemKind.Application:
                    AddApplication(sink, targets, item.Application!, item.Section, top, live, palette);
                    break;
                case ListItemKind.Confirm:
                    AddConfirm(sink, targets, _input.Confirmation!, item.Host, top, palette);
                    break;
                case ListItemKind.Actions:
                    AddActions(sink, targets, item.Host!, item.Section, top, item.Height, palette);
                    break;
                case ListItemKind.SettingsToggle:
                    AddSettingsToggle(sink, targets, item.Target, _input.Settings!, top, palette);
                    break;
                case ListItemKind.About:
                    AddAbout(sink, _input.Settings!, top, palette);
                    break;
            }
        }
        commands.Add(new PopClipCommand());

        var scrollbar = BuildScrollbar(_viewport, contentHeight, scrollOffset);
        if (scrollbar is { } bar)
        {
            commands.Add(new FillPathCommand(PanelPath.RoundedRect(bar.Thumb, 2), palette.TextTertiary.WithAlpha(0.4)));
        }

        AddFooter(commands, targets, footer, palette);
        commands.Add(new StrokePathCommand(PanelPath.RoundedRect(panel.Inset(0.5, 0.5), CornerRadius - 0.5), palette.Border, 1));

        if (_input.VisibleFocus is { } focus && targets.FirstOrDefault(target => target.Key == focus) is { } focused)
        {
            var clip = IsChrome(focused.Kind) ? panel : _viewport;
            commands.Add(new PushClipCommand(clip));
            commands.Add(new StrokePathCommand(PanelPath.RoundedRect(focused.Bounds.Inset(-1, -1), 7), palette.Focus, 2));
            commands.Add(new PopClipCommand());
        }

        AddGuides(items, listOrigin, height);
        var scene = new TrayPanelScene(Width, height, commands, targets, _accessible) { Guides = _guides };
        return new(scene, _viewport, scrollOffset, contentHeight, scrollbar);
    }

    /// <summary>
    /// Emits the alignment grid for the scene just laid out: the columns over the whole panel,
    /// then the centers and glyph boxes of the header, each visible list item and the footer.
    /// </summary>
    private void AddGuides(List<ListItem> items, double listOrigin, double height)
    {
        var all = new PanelRect(0, 0, Width, height);
        foreach (var (x, label) in new[]
        {
            (RowInset, "row/card edge"), (EdgeMargin, "edge"), (LeadingCenter, "leading center"), (TextLeft, "text"), (NestedTextLeft, "nested text"),
            (TrailingCenter, "trailing center"), (Width - EdgeMargin, "edge"), (RowContentRight, "button edge"),
            (Width - RowInset, "row/card edge")
        })
        {
            _guides.Add(new(PanelGuideKind.Column, x, label, all));
        }

        Line(HeaderHeight / 2, "header", new(0, 0, Width, HeaderHeight));
        if (_viewport.Y > HeaderHeight)
        {
            // The notice banner: its icon and its first (or only) line share one center.
            Line(HeaderHeight + 8 + 17, "notice", new(0, HeaderHeight, Width, _viewport.Y - HeaderHeight));
            Box(new(LeadingCenter - 8, HeaderHeight + 8 + 9, 16, 16), "notice icon");
        }
        _guides.Add(new(PanelGuideKind.Baseline, HeaderBaseline, "header baseline", new(TextLeft, 0, Width - TextLeft, HeaderHeight)));
        if (_input.Settings is null)
        {
            Box(new(EdgeMargin, HeaderHeight / 2 - 10, 20, 20), "logo");
        }
        else
        {
            Box(new(LeadingCenter - 8, HeaderHeight / 2 - 8, 16, 16), "back");
        }
        var footerTop = height - FooterHeight;
        Line(footerTop + FooterHeight / 2, "footer", new(0, footerTop, Width, FooterHeight));
        for (var i = 0; i < 3; i++)
        {
            var center = TrailingCenter - i * (ButtonSize + ButtonGap);
            Box(new(center - 8, footerTop + FooterHeight / 2 - 8, 16, 16), "footer icon");
        }

        foreach (var item in items)
        {
            var top = listOrigin + item.Y;
            if (top + item.Height <= _viewport.Y || top >= _viewport.Bottom)
            {
                continue;
            }
            var span = new PanelRect(0, top, Width, item.Height);
            switch (item.Kind)
            {
                case ListItemKind.Application:
                    Line(top + RowHeight / 2, "application", span);
                    Line(top + 17, "application name", span);
                    Line(top + 35, "application detail", span);
                    Box(new(EdgeMargin, top + RowHeight / 2 - 10, 20, 20), "application status");
                    break;
                case ListItemKind.Row:
                    Line(top + RowHeight / 2, "row", span);
                    Line(top + 17, "name", span);
                    Line(top + 35, "detail", span);
                    Box(new(item.Nested ? TextLeft : EdgeMargin, top + RowHeight / 2 - 10, 20, 20), "status");
                    // The buttons' icons, drawn while the row is hovered or focused.
                    for (var i = 0; i < (item.Host!.Id.AppHostPid != 0 ? 3 : 2); i++)
                    {
                        var center = TrailingCenter - i * (ButtonSize + ButtonGap);
                        Box(new(center - 8, top + RowHeight / 2 - 8, 16, 16), "row button icon");
                    }
                    break;
                case ListItemKind.SectionHeader when item.Section == PanelSection.Recent && _input.Settings is null:
                    Line(top + 16, "section", span);
                    Box(new(TrailingCenter - 8, top + 8, 16, 16), "recent chevron");
                    break;
                case ListItemKind.SectionHeader:
                    Line(top + 16, "section", span);
                    break;
                case ListItemKind.Actions:
                    var actions = GetRowActions(item.Host!, item.Section);
                    for (var i = 0; i < actions.Count; i++)
                    {
                        var itemTop = top + ActionListPadding + i * ActionItemHeight;
                        var middle = itemTop + ActionItemHeight / 2;
                        Line(middle, "action", new(0, itemTop, Width, ActionItemHeight));
                        // The applications nested under "Open in" draw their icon on the text column,
                        // as AddActions does; every other item's icon is on the leading column.
                        Box(actions[i].Kind == PanelTargetKind.OpenIn
                            ? new(TextLeft, middle - 8, 16, 16)
                            : new(LeadingCenter - 8, middle - 8, 16, 16),
                            actions[i].Kind == PanelTargetKind.OpenIn ? "open-in app icon" : "action icon");
                    }
                    break;
                case ListItemKind.SettingsToggle:
                    Line(top + 18, "setting", span);
                    break;
                case ListItemKind.Confirm:
                    // The question, the detail and the buttons, in the card that starts at top + 4.
                    Line(top + 4 + 18, "confirm question", span);
                    Line(top + 4 + 36, "confirm detail", span);
                    Line(top + ConfirmHeight - 4 - 10 - ConfirmButtonHeight / 2, "confirm buttons", span);
                    break;
                case ListItemKind.About:
                    Line(top + 14, "about", span);
                    for (var line = 0; line < 3; line++)
                    {
                        Line(top + 32 + line * 18, "about", span);
                    }
                    break;
                case ListItemKind.Empty:
                    Line(top + 72, "empty title", span);
                    Box(new(Width / 2 - 16, top + 20, 32, 32), "empty art");
                    break;
            }
        }

        void Line(double y, string label, PanelRect bounds) => _guides.Add(new(PanelGuideKind.Center, y, label, bounds));
        void Box(PanelRect bounds, string label) => _guides.Add(new(PanelGuideKind.Box, bounds.CenterY, label, bounds));
    }

    private const double NoticeTextWidth = Width - EdgeMargin - TextLeft;

    // The header's one line: the logo over the rows' status glyphs, "Aspire" where the AppHost
    // names start, then the connection dot and the status. "Aspire" is a fixed string, so its
    // slot is sized for 15 px semibold system text (about 49 DIPs in SF and Segoe UI Variable)
    // rather than measured, which keeps the layout identical on both platforms.
    private const double HeaderTitleWidth = 56;

    /// <summary>
    /// The header's baseline: the title's capitals are centered on the bar like the logo, and the
    /// smaller status text shares the title's baseline, as text of different sizes on one line should.
    /// </summary>
    internal static double HeaderBaseline => HeaderHeight / 2 + PanelFonts.CapHeight(PanelFontRole.Title) / 2;

    private void AddHeader(List<PanelCommand> commands, TrayViewState state, TrayPanelPalette palette)
    {
        var middle = HeaderHeight / 2;
        commands.Add(new LogoCommand(new(EdgeMargin, middle - 10, 20, 20)));
        var title = new PanelRect(TextLeft, middle - 10, HeaderTitleWidth, 20);
        commands.Add(new TextCommand(title, "Aspire", PanelFontRole.Title, palette.TextPrimary));
        AddLabel("header.title", "Aspire", title, chrome: true);
        var (status, dot) = TrayPanelPresentation.GetHeaderStatus(state, palette);
        // The dot is centered on the status text's capitals and digits ("3 running"), which sit
        // on the shared baseline.
        var statusMiddle = HeaderBaseline - PanelFonts.CapHeight(PanelFontRole.Body) / 2;
        commands.Add(new FillPathCommand(PanelPath.Circle(title.Right + 4, statusMiddle, 4), dot));
        var statusLeft = title.Right + 14;
        var statusBounds = new PanelRect(statusLeft, middle - 8, Width - EdgeMargin - statusLeft, 16);
        commands.Add(new TextCommand(statusBounds, status, PanelFontRole.Body, palette.TextSecondary, ExplicitBaseline: HeaderBaseline));
        AddLabel("header.status", status, statusBounds, chrome: true);
    }

    private void AddNotice(
        List<PanelCommand> commands,
        string notice,
        bool singleLine,
        double height,
        TrayPanelPalette palette,
        bool compact)
    {
        var banner = new PanelRect(RowInset, compact ? HeaderHeight : HeaderHeight + 8, Width - 2 * RowInset, height);
        AddLabel("notice", notice, banner, chrome: true);
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(banner, 6), palette.Banner));
        if (palette.IsHighContrast)
        {
            commands.Add(new StrokePathCommand(PanelPath.RoundedRect(banner.Inset(0.5, 0.5), 5.5), palette.Border, 1));
        }
        // The icon sits on the leading column and the text on the text column, like a row's.
        var iconY = compact ? banner.CenterY - 8 : banner.Y + 9;
        TrayPanelGlyphs.AddIcon(commands, PanelIcon.Alert, new(LeadingCenter - 8, iconY, 16, 16), palette.BannerText);
        var text = compact
            ? new PanelRect(TextLeft, banner.CenterY - 9, NoticeTextWidth, 18)
            : new PanelRect(TextLeft, banner.Y + 8, NoticeTextWidth, height - 16);
        commands.Add(singleLine
            ? new TextCommand(text, notice, PanelFontRole.Body, palette.BannerText)
            : new TextCommand(text, notice, PanelFontRole.Body, palette.BannerText, MaxLines: 2));
    }

    private void AddEmptyState(List<PanelCommand> commands, DiscoveryState discovery, double top, TrayPanelPalette palette)
    {
        var (title, hint) = discovery switch
        {
            DiscoveryState.Live => ("No AppHosts running", "Run “aspire run” in a project, or pin one to keep it here."),
            DiscoveryState.Connecting => ("Looking for AppHosts…", "Connecting to the Aspire CLI."),
            _ => ("AppHosts unavailable", "Running AppHosts will appear here once discovery is back.")
        };
        var art = new PanelRect(Width / 2 - 16, top + 20, 32, 32);
        if (discovery == DiscoveryState.Connecting)
        {
            TrayPanelGlyphs.AddStatus(commands, PanelStatusGlyph.Busy, art.Inset(2, 2), palette);
        }
        else
        {
            TrayPanelGlyphs.AddIcon(commands, PanelIcon.Layers, art, palette.TextTertiary);
        }
        var titleBounds = new PanelRect(20, top + 62, Width - 40, 20);
        var hintBounds = new PanelRect(44, top + 84, Width - 88, 34);
        commands.Add(new TextCommand(titleBounds, title, PanelFontRole.Name, palette.TextPrimary, PanelTextAlignment.Center));
        commands.Add(new TextCommand(hintBounds, hint, PanelFontRole.Body, palette.TextSecondary,
            PanelTextAlignment.Center, MaxLines: 2));
        AddLabel("empty.title", title, titleBounds, chrome: false);
        AddLabel("empty.hint", hint, hintBounds, chrome: false);
    }

    private void AddSectionHeader(List<PanelCommand> commands, List<PanelHitTarget> targets, PanelSection section, double top,
        TrayViewState state, TrayPanelPalette palette)
    {
        var label = section switch
        {
            PanelSection.Running => "RUNNING",
            PanelSection.Pinned => "PINNED",
            _ => $"RECENT · {state.RecentAppHosts.Count}"
        };
        var labelBounds = new PanelRect(20, top + 4, 200, 24);
        if (section != PanelSection.Recent)
        {
            commands.Add(new TextCommand(labelBounds, label, PanelFontRole.Section, palette.TextTertiary));
            AddLabel(section == PanelSection.Running ? "section.running" : "section.pinned",
                section == PanelSection.Running ? "Running" : "Pinned", labelBounds, chrome: false);
            return;
        }

        var expanded = _input.RecentExpanded;
        var toggle = new PanelRect(RowInset, top + 4, Width - 2 * RowInset, 24);
        var toggleKey = new PanelTargetKey(PanelTargetKind.ToggleRecent, section, null);
        AddInteractionFill(commands, toggleKey, toggle, palette, includeFocus: false);
        commands.Add(new TextCommand(labelBounds, label, PanelFontRole.Section, palette.TextTertiary));
        TrayPanelGlyphs.AddIcon(commands, expanded ? PanelIcon.ChevronDown : PanelIcon.ChevronRight,
            new(RowContentRight - 22, top + 8, 16, 16), palette.TextTertiary);
        var count = state.RecentAppHosts.Count;
        AddTarget(targets, toggleKey, toggle, expanded ? $"Hide {count} recent AppHosts" : $"Show {count} recent AppHosts", true, null);

        if (state.CanClearRecent)
        {
            var clear = new PanelRect(RowContentRight - 30 - 52, top + 6, 52, 20);
            var clearKey = new PanelTargetKey(PanelTargetKind.ClearRecent, section, null);
            AddInteractionFill(commands, clearKey, clear, palette, includeFocus: false);
            commands.Add(new TextCommand(clear, "Clear", PanelFontRole.Body, palette.Accent, PanelTextAlignment.Center));
            AddTarget(targets, clearKey, clear, "Clear recent AppHosts", true, null);
        }
    }

    private void AddApplication(List<PanelCommand> commands, List<PanelHitTarget> targets, TrayAppHostGroup application,
        PanelSection section, double top, bool live, TrayPanelPalette palette)
    {
        var expanded = _input.ExpandedApplications.Contains((section, application.Key!.Value));
        var key = new PanelTargetKey(PanelTargetKind.ToggleApplication, section, null) { Application = application.Key };
        var row = new PanelRect(RowInset, top + 2, Width - 2 * RowInset, RowHeight - 4);
        AddInteractionFill(commands, key, row, palette, includeFocus: false);
        var status = application.Status(live);
        var statusText = status switch
        {
            PanelStatusGlyph.Healthy => "Healthy",
            PanelStatusGlyph.Warning => "Needs attention",
            PanelStatusGlyph.Unhealthy => "Unhealthy",
            PanelStatusGlyph.Busy => "Starting or stopping",
            PanelStatusGlyph.Stopped => "Stopped",
            // Unknown while live only means that no health was reported; the rows say "Running" then.
            _ => live ? "Running" : "Status unavailable"
        };
        TrayPanelGlyphs.AddStatus(commands, status, new(EdgeMargin, top + 16, 20, 20), palette);
        commands.Add(new TextCommand(new(TextLeft, top + 8, TrailingCenter - TextLeft - 20, 18), application.Name,
            PanelFontRole.Name, palette.TextPrimary));
        var detail = $"{application.Hosts.Count} instances";
        Range? pathRange = null;
        if (application.Location is { } location)
        {
            var prefix = $"{detail} \u00b7 ";
            detail = prefix + location;
            pathRange = prefix.Length..detail.Length;
        }
        commands.Add(new TextCommand(new(TextLeft, top + 27, TrailingCenter - TextLeft - 20, 16),
            detail, PanelFontRole.Body, palette.TextSecondary) { TruncatablePath = pathRange });
        TrayPanelGlyphs.AddIcon(commands, expanded ? PanelIcon.ChevronDown : PanelIcon.ChevronRight,
            new(TrailingCenter - 8, top + 18, 16, 16), palette.TextSecondary);
        // Like a row's, the name carries the status and any location: hosts announce name changes, and
        // some screen readers skip descriptions. The rest always identifies the application.
        var checkout = application.Hosts[0].Checkout!;
        AddTarget(targets, key, row, $"{(expanded ? "Hide" : "Show")} {application.Hosts.Count} instances of {application.Name}, {statusText}"
                + (application.Location is null ? "" : $" \u00b7 {application.Location}"),
            true, null, description: $"{checkout.RelativeAppHostPath} in {checkout.RepositoryDirectory}",
            tooltip: $"{application.Name}\n{checkout.RepositoryDirectory}\n{checkout.RelativeAppHostPath}");
    }

    private void AddRow(List<PanelCommand> commands, List<PanelHitTarget> targets, AppHostMenuItem host, PanelSection section,
        double top, bool live, bool showPid, TrayPanelPalette palette, bool nested)
    {
        var rowKey = new PanelTargetKey(PanelTargetKind.Row, section, host.Id);
        var row = new PanelRect(RowInset, top + 2, Width - 2 * RowInset, RowHeight - 4);
        // A row whose action list is open keeps its buttons visible, so its "More" button can be
        // seen as the list's owner and clicked again to close it.
        var expanded = _input.ActionsRow == (section, host.Id);
        var active = expanded || IsWithinRow(_input.Hover, rowKey) || IsWithinRow(_input.Pressed, rowKey) || IsWithinRow(_input.VisibleFocus, rowKey);
        if (_input.Pressed == rowKey && host.CanOpenDashboard)
        {
            commands.Add(new FillPathCommand(PanelPath.RoundedRect(row, 6), palette.Pressed));
        }
        else if (active)
        {
            commands.Add(new FillPathCommand(PanelPath.RoundedRect(row, 6), palette.Hover));
        }

        TrayPanelGlyphs.AddStatus(commands, TrayPanelPresentation.GetStatusGlyph(host, live), new(nested ? TextLeft : EdgeMargin, top + 16, 20, 20), palette);

        var buttons = host.Id.AppHostPid != 0
            ? new[] { PanelTargetKind.Dashboard, PanelTargetKind.Stop, PanelTargetKind.More }
            : [PanelTargetKind.Start, PanelTargetKind.More];
        var textRight = active
            ? RowContentRight - buttons.Length * ButtonSize - (buttons.Length - 1) * ButtonGap - 8
            : Width - EdgeMargin;
        var (detail, pathRange) = TrayPanelPresentation.GetRowDetail(host, live, showPid, nested);
        var textLeft = nested ? NestedTextLeft : TextLeft;
        commands.Add(new TextCommand(new(textLeft, top + 8, textRight - textLeft, 18), host.DisplayName, PanelFontRole.Name, palette.TextPrimary));
        commands.Add(new TextCommand(new(textLeft, top + 27, textRight - textLeft, 16), detail, PanelFontRole.Body,
            pathRange is null ? palette.Danger : palette.TextSecondary) { TruncatablePath = pathRange });

        // The row is a button that opens the dashboard; say so, since its name only describes the AppHost.
        // A nested row is named after its branch or worktree, so its description also carries the AppHost
        // path that tells instances of one application apart.
        var opensDashboard = host.CanOpenDashboard ? "Opens the dashboard" : null;
        AddTarget(targets, rowKey, row, GetRowAccessibleName(host, detail), true, host,
            description: !nested ? opensDashboard
                : opensDashboard is null ? host.Id.AppHostPath
                : $"{opensDashboard}. {host.Id.AppHostPath}",
            tooltip: nested ? $"{host.DisplayName}\n{host.Checkout!.Directory}" : null);
        var x = RowContentRight - buttons.Length * ButtonSize - (buttons.Length - 1) * ButtonGap;
        foreach (var kind in buttons)
        {
            var bounds = new PanelRect(x, top + (RowHeight - ButtonSize) / 2, ButtonSize, ButtonSize);
            x += ButtonSize + ButtonGap;
            var key = rowKey with { Kind = kind };
            var (icon, name, tooltip, enabled) = kind switch
            {
                PanelTargetKind.Dashboard => (PanelIcon.ExternalLink, $"Open dashboard for {host.DisplayName}", "Open dashboard", host.CanOpenDashboard),
                PanelTargetKind.Stop => (PanelIcon.Stop, $"Stop {host.DisplayName}", "Stop", host.CanStop),
                PanelTargetKind.Start => (PanelIcon.Play, $"Start {host.DisplayName}", "Start", host.CanStart),
                _ => (PanelIcon.More, expanded ? $"Hide actions for {host.DisplayName}" : $"More actions for {host.DisplayName}",
                    expanded ? "Hide actions" : "More actions", true)
            };
            // Keep targets hit-testable while their icons are hidden so hovering the row can reveal them.
            AddTarget(targets, key, bounds, name, enabled, host, tooltip: tooltip);
            if (!active)
            {
                continue;
            }
            if (kind == PanelTargetKind.More && expanded && _input.Hover != key && _input.Pressed != key)
            {
                // Mark the button as selected while its list is open, like the gear for Settings.
                commands.Add(new FillPathCommand(PanelPath.RoundedRect(bounds, 6), palette.Pressed));
            }
            if (enabled)
            {
                AddInteractionFill(commands, key, bounds, palette, includeFocus: false);
            }
            var color = !enabled ? palette.TextTertiary.WithAlpha(0.45)
                : _input.Hover == key || _input.Pressed == key ? palette.TextPrimary
                : palette.TextSecondary;
            TrayPanelGlyphs.AddIcon(commands, icon, bounds.Inset(ButtonGlyphInset, ButtonGlyphInset), color);
        }
    }

    /// <summary>
    /// The items of a row's action list, in display order. "Open in" is one item; while it is
    /// expanded, the installed applications follow it as nested items.
    /// </summary>
    private List<(PanelTargetKind Kind, int Item, PanelIcon Icon, string Label, string Name)> GetRowActions(AppHostMenuItem host, PanelSection section)
    {
        var name = host.DisplayName;
        var actions = new List<(PanelTargetKind, int, PanelIcon, string, string)>();
        if (_input.OpenInApplications.Count > 0)
        {
            actions.Add((PanelTargetKind.OpenInMenu, 0, PanelIcon.AppWindow, "Open in",
                _input.OpenInExpanded ? $"Hide applications to open {name} in" : $"Open {name} in…"));
            for (var i = 0; _input.OpenInExpanded && i < _input.OpenInApplications.Count; i++)
            {
                var application = _input.OpenInApplications[i];
                actions.Add((PanelTargetKind.OpenIn, i, PanelIcon.AppWindow, application, $"Open {name} in {application}"));
            }
        }
        actions.Add((PanelTargetKind.ShowInFolder, 0, PanelIcon.Folder, $"Show in {_input.FileManagerName}", $"Show {name} in {_input.FileManagerName}"));
        actions.Add((PanelTargetKind.CopyPath, 0, PanelIcon.Copy, "Copy path", $"Copy the folder path of {name}"));
        actions.Add(host.IsPinned
            ? (PanelTargetKind.TogglePin, 0, PanelIcon.Unpin, "Unpin", $"Unpin {name}")
            : (PanelTargetKind.TogglePin, 0, PanelIcon.Pin, "Pin", $"Pin {name}"));
        if (section == PanelSection.Recent)
        {
            actions.Add((PanelTargetKind.RemoveRecent, 0, PanelIcon.Remove, "Remove from recent", $"Remove {name} from recent AppHosts"));
        }
        return actions;
    }

    /// <summary>
    /// Draws a row's action list: a card under the row with one item per action, each an icon and
    /// a label. It looks the same on both platforms, unlike the native menus it replaces, and its
    /// items are ordinary targets, so the keyboard and screen readers reach them like any button.
    /// </summary>
    private void AddActions(List<PanelCommand> commands, List<PanelHitTarget> targets, AppHostMenuItem host, PanelSection section,
        double top, double height, TrayPanelPalette palette)
    {
        var card = new PanelRect(RowInset, top, Width - 2 * RowInset, height - ActionListGap);
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(card, 8), palette.Gutter));
        commands.Add(new StrokePathCommand(PanelPath.RoundedRect(card.Inset(0.5, 0.5), 7.5), palette.Border, 1));
        var y = card.Y + ActionListPadding;
        foreach (var (kind, index, icon, label, name) in GetRowActions(host, section))
        {
            var item = new PanelRect(card.X + ActionListPadding, y, card.Width - 2 * ActionListPadding, ActionItemHeight);
            var key = new PanelTargetKey(kind, section, host.Id, index);
            AddInteractionFill(commands, key, item, palette, includeFocus: false);
            var iconColor = _input.Hover == key ? palette.TextPrimary : palette.TextSecondary;
            if (kind == PanelTargetKind.OpenIn)
            {
                // Applications are nested under "Open in": their own icon where the labels above
                // start, and the name after it.
                var fallback = new List<PanelCommand>();
                TrayPanelGlyphs.AddIcon(fallback, PanelIcon.AppWindow, new(TextLeft, item.Y + 7, 16, 16), iconColor);
                commands.Add(new AppIconCommand(new(TextLeft, item.Y + 7, 16, 16), _input.OpenInApplications[index], fallback));
                commands.Add(new TextCommand(new(NestedTextLeft, item.Y, item.Right - 8 - NestedTextLeft, item.Height), label,
                    PanelFontRole.Body, palette.TextPrimary));
            }
            else
            {
                // Line the icons up with the status glyphs and the labels with the AppHost names above.
                TrayPanelGlyphs.AddIcon(commands, icon, new(22, item.Y + 7, 16, 16), iconColor);
                var labelRight = item.Right - 8;
                if (kind == PanelTargetKind.OpenInMenu)
                {
                    // A chevron on the right tells that the item opens the applications under it.
                    labelRight -= 24;
                    TrayPanelGlyphs.AddIcon(commands, _input.OpenInExpanded ? PanelIcon.ChevronDown : PanelIcon.ChevronRight,
                        new(TrailingCenter - 8, item.Y + 7, 16, 16), palette.TextTertiary);
                }
                commands.Add(new TextCommand(new(TextLeft, item.Y, labelRight - TextLeft, item.Height), label, PanelFontRole.Body, palette.TextPrimary));
            }
            AddTarget(targets, key, item, name, true, host);
            y += ActionItemHeight;
        }
    }

    /// <summary>
    /// Draws an inline confirmation strip: a question, one line of detail, and a row of controls
    /// (Cancel, then the destructive button).
    /// </summary>
    private void AddConfirm(List<PanelCommand> commands, List<PanelHitTarget> targets, PanelConfirmation confirm, AppHostMenuItem? host,
        double top, TrayPanelPalette palette)
    {
        var card = new PanelRect(RowInset, top + 4, Width - 2 * RowInset, ConfirmHeight - 8);
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(card, 8), palette.Gutter));
        commands.Add(new StrokePathCommand(PanelPath.RoundedRect(card.Inset(0.5, 0.5), 7.5), palette.Border, 1));

        var name = host?.DisplayName ?? "";
        var (question, detail, accept, acceptName) = confirm.Kind switch
        {
            PanelConfirmKind.ClearRecent => ("Clear recent AppHosts?", "Pinned AppHosts are kept.", "Clear", "Clear recent AppHosts"),
            _ => ($"{name} was not found", host!.Id.AppHostPath, "Remove", $"Remove {name} from recent AppHosts")
        };
        var textWidth = card.Width - 24;
        var questionBounds = new PanelRect(card.X + 12, card.Y + 9, textWidth, 18);
        var detailBounds = new PanelRect(card.X + 12, card.Y + 28, textWidth, 16);
        commands.Add(new TextCommand(questionBounds, question, PanelFontRole.Name, palette.TextPrimary));
        commands.Add(new TextCommand(detailBounds, detail, PanelFontRole.Body, palette.TextSecondary,
            Truncation: confirm.Kind == PanelConfirmKind.RemoveMissing ? PanelTruncation.Middle : PanelTruncation.End));
        AddLabel("confirm.question", question, questionBounds, chrome: false);
        AddLabel("confirm.detail", detail, detailBounds, chrome: false);

        var controlsY = card.Bottom - 10 - ConfirmButtonHeight;
        var section = confirm.Section;
        var id = host?.Id;
        const double ButtonWidth = 64;
        var acceptBounds = new PanelRect(card.Right - 10 - ButtonWidth, controlsY, ButtonWidth, ConfirmButtonHeight);
        var cancelBounds = new PanelRect(acceptBounds.X - 8 - ButtonWidth, controlsY, ButtonWidth, ConfirmButtonHeight);
        var cancelKey = new PanelTargetKey(PanelTargetKind.ConfirmCancel, section, id);
        var acceptKey = new PanelTargetKey(PanelTargetKind.ConfirmAccept, section, id);

        // Cancel is a neutral outlined button; the destructive one is filled with the danger
        // fill, which keeps its label readable where the danger text color would not.
        commands.Add(new FillPathCommand(PanelPath.RoundedRect(cancelBounds, 6), palette.Background));
        AddInteractionFill(commands, cancelKey, cancelBounds, palette, includeFocus: false);
        commands.Add(new StrokePathCommand(PanelPath.RoundedRect(cancelBounds.Inset(0.5, 0.5), 5.5), palette.Border, 1));
        commands.Add(new TextCommand(cancelBounds, "Cancel", PanelFontRole.Button, palette.TextPrimary, PanelTextAlignment.Center));
        AddTarget(targets, cancelKey, cancelBounds, "Cancel", true, host);

        commands.Add(new FillPathCommand(PanelPath.RoundedRect(acceptBounds, 6), palette.DangerFill));
        if (_input.Pressed == acceptKey || _input.Hover == acceptKey)
        {
            // Darken the filled button: the shared hover tints are tuned for the panel background.
            commands.Add(new FillPathCommand(PanelPath.RoundedRect(acceptBounds, 6),
                PanelColor.FromRgba(0, 0, 0, _input.Pressed == acceptKey ? 0.22 : 0.12)));
        }
        if (palette.IsHighContrast)
        {
            commands.Add(new StrokePathCommand(PanelPath.RoundedRect(acceptBounds.Inset(0.5, 0.5), 5.5), palette.Border, 1));
        }
        commands.Add(new TextCommand(acceptBounds, accept, PanelFontRole.Button, palette.OnColor, PanelTextAlignment.Center));
        AddTarget(targets, acceptKey, acceptBounds, acceptName, true, host);
    }

    private void AddSettingsHeader(List<PanelCommand> commands, List<PanelHitTarget> targets, TrayPanelPalette palette)
    {
        // The back arrow sits on the leading column, where the logo is in the list view.
        var back = new PanelRect(LeadingCenter - ButtonSize / 2, (HeaderHeight - ButtonSize) / 2, ButtonSize, ButtonSize);
        var backKey = new PanelTargetKey(PanelTargetKind.Back, PanelSection.None, null);
        AddInteractionFill(commands, backKey, back, palette, includeFocus: false);
        TrayPanelGlyphs.AddIcon(commands, PanelIcon.ChevronLeft, back.Inset(ButtonGlyphInset, ButtonGlyphInset), _input.Hover == backKey ? palette.TextPrimary : palette.TextSecondary);
        AddTarget(targets, backKey, back, "Back to AppHosts", true, null, tooltip: "Back");
        var title = new PanelRect(TextLeft, (HeaderHeight - 20) / 2, Width - EdgeMargin - TextLeft, 20);
        commands.Add(new TextCommand(title, TraySettingsText.PanelTitle, PanelFontRole.Title, palette.TextPrimary));
        AddLabel("settings.title", TraySettingsText.PanelTitle, title, chrome: true);
    }

    private void AddSettingsToggle(List<PanelCommand> commands, List<PanelHitTarget> targets, PanelTargetKind kind, PanelSettings settings,
        double top, TrayPanelPalette palette)
    {
        var row = new PanelRect(RowInset, top + 2, Width - 2 * RowInset, SettingsRowHeight - 4);
        var key = new PanelTargetKey(kind, PanelSection.None, null);
        var startup = settings.Startup;
        var on = startup?.Enabled == true;
        // Turning it off always works; turning it on needs a stable native installation.
        var enabled = startup is not null && (on || startup.CanEnable);
        var title = TraySettingsText.PanelStartupOption;
        var status = startup is null ? settings.StartupError ?? "" : TraySettingsText.GetStartupStatus(startup, settings.StartupError);
        var error = settings.StartupError is not null;
        var description = string.IsNullOrEmpty(status) ? TraySettingsText.StartupDescription : status.Replace(Environment.NewLine, " ");
        if (enabled)
        {
            AddInteractionFill(commands, key, row, palette, includeFocus: false);
        }
        var toggle = new PanelRect(RowContentRight - 36, top + 9, 32, 18);
        var textWidth = toggle.X - 12 - 20;
        commands.Add(new TextCommand(new(20, top + 8, textWidth, 20), title, PanelFontRole.Name,
            enabled ? palette.TextPrimary : palette.TextTertiary));
        commands.Add(new TextCommand(new(20, top + 28, textWidth, 30), description, PanelFontRole.Body,
            error ? palette.Danger : palette.TextSecondary, MaxLines: 2));
        TrayPanelGlyphs.AddToggle(commands, on, enabled, toggle, palette);
        AddTarget(targets, key, row, title, enabled, null, PanelAccessibleRole.Switch, on, description);
    }

    private void AddAbout(List<PanelCommand> commands, PanelSettings settings, double top, TrayPanelPalette palette)
    {
        var name = new PanelRect(20, top + 4, Width - 40, 20);
        commands.Add(new TextCommand(name, "Aspire Tray", PanelFontRole.Name, palette.TextPrimary));
        AddLabel("about.name", "Aspire Tray", name, chrome: false);
        var lines = TraySettingsText.GetVersionText().Split(Environment.NewLine)
            .Append(TraySettingsText.GetAboutDescription(settings.Preview));
        var y = top + 24;
        var index = 0;
        foreach (var line in lines)
        {
            // Informational versions carry a long commit hash at the end; keep both ends visible.
            var bounds = new PanelRect(20, y, Width - 40, 16);
            commands.Add(new TextCommand(bounds, line, PanelFontRole.Body, palette.TextSecondary, Truncation: PanelTruncation.Middle));
            AddLabel($"about.line{index++}", line, bounds, chrome: false);
            y += 18;
        }
    }

    private void AddFooter(List<PanelCommand> commands, List<PanelHitTarget> targets, PanelRect footer, TrayPanelPalette palette)
    {
        // Three icon buttons on the right, each with a tooltip: Settings, Documentation, Quit.
        var right = RowContentRight;
        foreach (var (kind, icon, name, tooltip, description, x) in new[]
        {
            (PanelTargetKind.Settings, PanelIcon.Gear, _input.Settings is null ? "Settings" : "Close settings",
                _input.Settings is null ? "Settings" : "Close settings", (string?)null, right - 3 * ButtonSize - 2 * ButtonGap),
            (PanelTargetKind.Documentation, PanelIcon.Globe, "Open Aspire documentation", "Documentation", null, right - 2 * ButtonSize - ButtonGap),
            (PanelTargetKind.Quit, PanelIcon.Power, _input.QuitVerb, _input.QuitVerb, _input.QuitVerb, right - ButtonSize)
        })
        {
            var bounds = new PanelRect(x, footer.Y + (FooterHeight - ButtonSize) / 2, ButtonSize, ButtonSize);
            var key = new PanelTargetKey(kind, PanelSection.None, null);
            if (kind == PanelTargetKind.Settings && _input.Settings is not null && _input.Hover != key && _input.Pressed != key)
            {
                // Mark the gear as selected while its view is open; clicking it again goes back.
                commands.Add(new FillPathCommand(PanelPath.RoundedRect(bounds, 6), palette.Pressed));
            }
            AddInteractionFill(commands, key, bounds, palette, includeFocus: false);
            TrayPanelGlyphs.AddIcon(commands, icon, bounds.Inset(ButtonGlyphInset, ButtonGlyphInset), _input.Hover == key ? palette.TextPrimary : palette.TextSecondary);
            AddTarget(targets, key, bounds, name, true, null, description: description, tooltip: tooltip);
        }
    }

    private void AddInteractionFill(List<PanelCommand> commands, PanelTargetKey key, PanelRect bounds, TrayPanelPalette palette, bool includeFocus)
    {
        var color = _input.Pressed == key ? palette.Pressed
            : _input.Hover == key || (includeFocus && _input.VisibleFocus == key) ? palette.Hover
            : (PanelColor?)null;
        if (color is { } fill)
        {
            commands.Add(new FillPathCommand(PanelPath.RoundedRect(bounds, 6), fill));
        }
    }

    private void AddTarget(List<PanelHitTarget> targets, PanelTargetKey key, PanelRect bounds, string name, bool enabled, AppHostMenuItem? host,
        PanelAccessibleRole role = PanelAccessibleRole.Button, bool? isChecked = null, string? description = null, string? tooltip = null)
    {
        var hit = IsChrome(key.Kind) ? bounds : bounds.Intersect(_viewport);
        var target = new PanelHitTarget(key, bounds, hit, name, enabled, host, role, isChecked, tooltip);
        targets.Add(target);
        _accessible.Add(new(PanelAccessibleKey.For(key), role, name, bounds, hit, target, description));
    }

    /// <summary>
    /// Adds read-only text to the accessibility tree. Text in the scrolled list reports only the part
    /// visible through the list clip, like hit targets; <paramref name="chrome"/> text never scrolls.
    /// </summary>
    private void AddLabel(string label, string text, PanelRect bounds, bool chrome)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        _accessible.Add(new(PanelAccessibleKey.For(label), PanelAccessibleRole.Text, text, bounds, chrome ? bounds : bounds.Intersect(_viewport)));
    }

    private static Scrollbar? BuildScrollbar(PanelRect viewport, double contentHeight, double scrollOffset)
    {
        var trackTop = viewport.Y + ScrollbarInset;
        var trackHeight = viewport.Height - 2 * ScrollbarInset;
        var scrollRange = contentHeight - viewport.Height;
        if (scrollRange <= 0 || trackHeight <= 0)
        {
            return null;
        }

        var thumbHeight = Math.Min(trackHeight, Math.Max(ScrollbarMinimumThumbHeight, trackHeight * viewport.Height / contentHeight));
        var trackTravel = trackHeight - thumbHeight;
        var thumbTop = trackTop + (trackTravel == 0 ? 0 : trackTravel * scrollOffset / scrollRange);
        return new(new(Width - 7, thumbTop, 4, thumbHeight), trackTop, trackHeight, trackTravel, scrollRange);
    }

    /// <summary>Targets in the fixed header or footer, outside the scrolled list.</summary>
    internal static bool IsChrome(PanelTargetKind kind)
        => kind is PanelTargetKind.Documentation or PanelTargetKind.Settings or PanelTargetKind.Quit or PanelTargetKind.Back;

    private static bool IsWithinRow(PanelTargetKey? key, PanelTargetKey row)
        => key is { } value && value.Host == row.Host && value.Section == row.Section
            && value.Kind is PanelTargetKind.Row or PanelTargetKind.Dashboard or PanelTargetKind.Stop
                or PanelTargetKind.Start or PanelTargetKind.More;

    private static string GetRowAccessibleName(AppHostMenuItem host, string detail) => $"{host.DisplayName}, {detail}";

    /// <summary>The state needed to lay out a frame, without a reference to the interaction controller.</summary>
    internal readonly record struct Input(
        TrayViewState State,
        TrayAppHostSections Sections,
        TrayPanelPalette Palette,
        double MaxHeight,
        double ScrollOffset,
        PanelTargetKey? Hover,
        PanelTargetKey? Pressed,
        PanelTargetKey? VisibleFocus,
        bool RecentExpanded,
        IReadOnlySet<(PanelSection Section, TrayApplicationKey Application)> ExpandedApplications,
        PanelConfirmation? Confirmation,
        PanelSettings? Settings,
        (PanelSection Section, AppHostId Host)? ActionsRow,
        bool OpenInExpanded,
        IReadOnlyList<string> OpenInApplications,
        string FileManagerName,
        string QuitVerb);

    /// <summary>The scene and the scroll geometry used for this frame's pointer interactions.</summary>
    internal readonly record struct Result(TrayPanelScene Scene, PanelRect Viewport, double ScrollOffset, double ContentHeight, Scrollbar? Scrollbar);

    internal readonly record struct Scrollbar(PanelRect Thumb, double TrackTop, double TrackHeight, double TrackTravel, double ScrollRange);

    private enum ListItemKind
    {
        Application,
        Empty,
        SectionHeader,
        Row,
        Confirm,
        SettingsToggle,
        About,
        Actions
    }

    /// <summary>One item of the scrolled list. <see cref="Target"/> tells Settings items apart.</summary>
    private readonly record struct ListItem(ListItemKind Kind, double Y, double Height, PanelSection Section, AppHostMenuItem? Host,
        PanelTargetKind Target, TrayAppHostGroup? Application, bool Nested);
}

/// <summary>A pending inline confirmation. <see cref="Host"/> is null for Clear recent.</summary>
internal sealed record PanelConfirmation(PanelConfirmKind Kind, PanelSection Section, AppHostMenuItem? Host);
