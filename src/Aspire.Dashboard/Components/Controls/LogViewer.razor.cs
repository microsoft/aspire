// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Shared.ConsoleLogs;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components;

/// <summary>
/// A log viewing UI component that shows a live view of a log, with syntax highlighting and automatic scrolling.
/// </summary>
public sealed partial class LogViewer
{
    private const string ScrollContainerId = "logScrollContainer";
    private static readonly IEqualityComparer<LogEntry> s_logEntryComparer = EqualityComparer<LogEntry>.Create(
        static (x, y) => ReferenceEquals(x, y) ||
            (x is not null && y is not null && x.Type is not LogEntryType.Pause && x.Type == y.Type && x.LineNumber == y.LineNumber),
        // Line numbers distinguish identical log messages after insertion. Pause rows don't receive
        // line numbers, so preserve instance identity for them.
        static item => item.Type is LogEntryType.Pause
            ? ReferenceEqualityComparer.Instance.GetHashCode(item)
            : HashCode.Combine(item.Type, item.LineNumber));
    private static readonly MarkupString s_spaceMarkup = new MarkupString("&#32;");

    private LogEntries? _logEntries;

    private IList<LogEntry>? _visibleEntriesCache;
    private string? _appliedFilterText;
    private bool _appliedShowTimestamp;
    private bool _appliedShowResourcePrefix;
    private bool _appliedIsTimestampUtc;
    private bool _visibleEntriesChanged;
    // Total item count last returned to Virtualize, used to detect refreshes that shrink the list.
    private int _providedItemCount;

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required ILogger<LogViewer> Logger { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsStringsLoc { get; init; }

    [Parameter]
    public LogEntries? LogEntries { get; set; } = null!;

    [Parameter]
    public bool ShowTimestamp { get; set; }

    [Parameter]
    public bool ShowResourcePrefix { get; set; }

    [Parameter]
    public bool IsTimestampUtc { get; set; }

    [Parameter]
    public bool NoWrapLogs { get; set; }

    [Parameter]
    public bool ShowNoLogsMessage { get; set; }

    [Parameter]
    public string? NoLogsMessage { get; set; }

    [Parameter]
    public string? FilterText { get; set; }

    private Virtualize<LogEntry>? VirtualizeRef { get; set; }

    public async Task RefreshDataAsync()
    {
        // Entries may have been appended or evicted (circular buffer) since the last render, so drop
        // the cached filtered view before Virtualize re-queries through GetItems.
        _visibleEntriesCache = null;

        await RefreshVirtualizeAsync();
    }

    private async Task RefreshVirtualizeAsync()
    {
        if (VirtualizeRef == null)
        {
            return;
        }

        var previousItemCount = _providedItemCount;

        await VirtualizeRef.RefreshDataAsync();
        StateHasChanged();

        if (_providedItemCount < previousItemCount && _providedItemCount > 0)
        {
            // Work around Virtualize not resetting its window when the item count shrinks in place
            // (removing a source or narrowing the filter). RefreshDataAsync keeps the old start index
            // unless it is past the new count, so a window that started at item 15 renders only the
            // tail of a 19-item list behind an empty spacer. Virtualize normally corrects this when
            // the spacer becomes visible, but it ignores that callback after it has restored a scroll
            // anchor (for example while history streams in), and the callback doesn't fire again.
            // Scrolling to the newest entry re-clamps the window and resets that scroll state.
            // Remove when https://github.com/dotnet/aspnetcore/issues/71134 is fixed.
            await ScrollToLastEntryAsync(_providedItemCount - 1);
        }
    }

    private async Task ScrollToLastEntryAsync(int lastIndex)
    {
        try
        {
            await VirtualizeRef!.ScrollToItemAsync(lastIndex);
        }
        catch (InvalidOperationException)
        {
            // Virtualize throws until its JS interop has initialized, which means it hasn't rendered
            // a stale window that needs correcting.
        }
    }

    protected override void OnParametersSet()
    {
        if (_logEntries != LogEntries)
        {
            Logger.LogDebug("Log entries changed.");

            _logEntries = LogEntries;
            _visibleEntriesCache = null;
        }

        var filterChanged = !string.Equals(_appliedFilterText, FilterText, StringComparison.Ordinal);
        var searchableFieldsChanged =
            _appliedShowTimestamp != ShowTimestamp ||
            _appliedShowResourcePrefix != ShowResourcePrefix ||
            _appliedIsTimestampUtc != IsTimestampUtc;

        _appliedFilterText = FilterText;
        _appliedShowTimestamp = ShowTimestamp;
        _appliedShowResourcePrefix = ShowResourcePrefix;
        _appliedIsTimestampUtc = IsTimestampUtc;

        if (filterChanged || (searchableFieldsChanged && !string.IsNullOrWhiteSpace(FilterText)))
        {
            _visibleEntriesCache = null;

            // Virtualize only re-queries GetItems on an explicit RefreshDataAsync call.
            // We can't call it here (OnParametersSet) because Virtualize.RefreshDataAsync()
            // triggers a child-component re-render mid-lifecycle, which creates re-entrant
            // rendering in Blazor Server. Additionally, OnParametersSetAsync would cause a
            // double-render (sync portion renders stale items, then re-renders after await).
            // Deferring to OnAfterRenderAsync guarantees the full component tree has rendered
            // with the new state, and the cache is already warm from the razor markup's call
            // to GetVisibleEntries() (for the "no logs match" message).
            _visibleEntriesChanged = true;
        }

        base.OnParametersSet();
    }

    private ValueTask<ItemsProviderResult<LogEntry>> GetItems(ItemsProviderRequest r)
    {
        var entries = GetVisibleEntries();
        _providedItemCount = entries.Count;

        return ValueTask.FromResult(new ItemsProviderResult<LogEntry>(entries.Skip(r.StartIndex).Take(r.Count), entries.Count));
    }

    private IList<LogEntry> GetVisibleEntries()
    {
        if (_visibleEntriesCache is { } cached)
        {
            return cached;
        }

        var entries = _logEntries?.GetEntries();
        if (entries is null)
        {
            return _visibleEntriesCache = Array.Empty<LogEntry>();
        }

        var filterText = FilterText;
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return _visibleEntriesCache = entries;
        }

        return _visibleEntriesCache = entries.Where(e => MatchesFilter(e, filterText)).ToList();
    }

    private bool MatchesFilter(LogEntry entry, string filterText)
    {
        if (entry.Type is LogEntryType.Pause)
        {
            return false;
        }

        return GetSearchableText(entry).Contains(filterText, StringComparison.OrdinalIgnoreCase);
    }

    private string GetSearchableText(LogEntry entry)
    {
        var builder = new StringBuilder();

        // Keep this in sync with the row markup in LogViewer.razor. Filtering should match only text
        // users can see: optional/display-formatted timestamps, optional resource prefixes, the stderr
        // badge, and the ANSI-stripped log message. RawContent is not enough because it contains hidden
        // ISO timestamps and raw ANSI escape sequences.
        if (ShowTimestamp && entry.Timestamp is { } timestamp)
        {
            AppendSearchablePart(builder, GetDisplayTimestamp(timestamp));
        }

        if (ShowResourcePrefix && entry.ResourcePrefix is { } resourcePrefix)
        {
            AppendSearchablePart(builder, resourcePrefix);
        }

        if (entry.Type is LogEntryType.Error)
        {
            AppendSearchablePart(builder, "stderr");
        }

        if (entry.GetStrippedLogContent() is { } content)
        {
            AppendSearchablePart(builder, content);
        }

        return builder.ToString();
    }

    private static void AppendSearchablePart(StringBuilder builder, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append(' ');
        }

        builder.Append(value);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_visibleEntriesChanged)
        {
            _visibleEntriesChanged = false;

            // The filtered view was already rebuilt for the new parameters during this render pass
            // (GetVisibleEntries runs from the markup to decide the "no logs match" message), so just
            // re-query Virtualize. Calling the public RefreshDataAsync here would null the cache and
            // force a second full scan of the log buffer.
            await RefreshVirtualizeAsync();
        }

        if (firstRender)
        {
            Logger.LogDebug("Initializing log viewer.");

            // Focus the scroll container without showing the focus ring. The container is a large
            // content area where a visible focus indicator would be visually noisy on initial load.
            await JS.InvokeVoidAsync("focusElement", ScrollContainerId, true);
        }
    }

    private string GetDisplayTimestamp(DateTimeOffset timestamp)
    {
        return IsTimestampUtc
            ? FormatHelpers.FormatUtcDateTime(TimeProvider, timestamp.UtcDateTime)
            : FormatHelpers.FormatDateTime(TimeProvider, timestamp.UtcDateTime);
    }

    private string GetLogContainerClass()
    {
        return $"log-container console-container {(NoWrapLogs ? "wrap-log-container" : null)}";
    }

}
