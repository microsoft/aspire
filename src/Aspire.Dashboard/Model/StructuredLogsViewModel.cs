// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;

namespace Aspire.Dashboard.Model;

public class StructuredLogsViewModel
{
    private readonly DashboardDataSource _dataSource;
    private readonly List<FieldTelemetryFilter> _filters = new();

    private PagedResult<LogSummary>? _logs;
    private ResourceKey? _resourceKey;
    private IReadOnlyList<ResourceKey>? _resourceKeys;
    private string _filterText = string.Empty;
    private int _logsStartIndex;
    private int _logsCount;
    private LogLevel? _logLevel;

    public StructuredLogsViewModel(DashboardDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public ResourceKey? ResourceKey { get => _resourceKey; set => SetValue(ref _resourceKey, value); }

    /// <summary>
    /// Gets or sets the resources to include when several resources are selected. When set, it's used instead of
    /// <see cref="ResourceKey"/>, and an empty list matches no data because none of the selected resources have telemetry.
    /// </summary>
    public IReadOnlyList<ResourceKey>? ResourceKeys
    {
        get => _resourceKeys;
        set
        {
            if (_resourceKeys is null ? value is null : value is not null && _resourceKeys.SequenceEqual(value))
            {
                return;
            }

            _resourceKeys = value;
            _logs = null;
        }
    }
    public string FilterText { get => _filterText; set => SetValue(ref _filterText, value); }
    public IReadOnlyList<FieldTelemetryFilter> Filters => _filters;

    public void ClearFilters()
    {
        _filters.Clear();
        ClearData();
    }

    public void AddFilter(FieldTelemetryFilter filter)
    {
        // Don't add duplicate filters.
        foreach (var existingFilter in _filters)
        {
            if (existingFilter.Equals(filter))
            {
                return;
            }
        }

        _filters.Add(filter);
        ClearData();
    }

    public bool RemoveFilter(FieldTelemetryFilter filter)
    {
        if (_filters.Remove(filter))
        {
            ClearData();
            return true;
        }
        return false;
    }

    public int StartIndex { get => _logsStartIndex; set => SetValue(ref _logsStartIndex, value); }
    public int Count { get => _logsCount; set => SetValue(ref _logsCount, value); }
    public LogLevel? LogLevel { get => _logLevel; set => SetValue(ref _logLevel, value); }

    private void SetValue<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        ClearData();
    }

    public async Task<PagedResult<LogSummary>> GetLogsAsync(CancellationToken cancellationToken)
    {
        if (ResourceKeys is { Count: 0 })
        {
            return PagedResult<LogSummary>.Empty;
        }

        var logs = _logs;
        if (logs == null)
        {
            var filters = GetFilters();

            logs = await _dataSource.TelemetryRepository.GetLogSummariesAsync(new GetLogsContext
            {
                ResourceKeys = ResourceKeys ?? (ResourceKey is { } key ? [key] : []),
                StartIndex = StartIndex,
                Count = Count,
                Filters = filters,
                LatestItemCount = DashboardUIHelpers.MaxVirtualizedItemCount
            }, cancellationToken).ConfigureAwait(false);
        }

        return logs;
    }

    public List<TelemetryFilter> GetFilters() => BuildFilters(Filters, FilterText, _logLevel);

    /// <summary>
    /// Gets how many logs each log level has, with every filter except the log level filters applied.
    /// </summary>
    /// <remarks>
    /// Like the resource filter's counts, a level's count doesn't change when the level is unselected, so it says how
    /// many logs selecting it shows.
    /// </remarks>
    public Task<Dictionary<LogLevel, int>> GetLogLevelCountsAsync(CancellationToken cancellationToken)
    {
        if (ResourceKeys is { Count: 0 })
        {
            return Task.FromResult(new Dictionary<LogLevel, int>());
        }

        return _dataSource.TelemetryRepository.GetLogLevelCountsAsync(new GetLogsContext
        {
            ResourceKeys = ResourceKeys ?? (ResourceKey is { } key ? [key] : []),
            StartIndex = 0,
            Count = 0,
            Filters = BuildFilters([.. Filters.Where(filter => !IsLogLevelExclusion(filter))], FilterText, logLevel: null)
        }, cancellationToken);
    }

    /// <summary>
    /// Builds the complete filter list from field filters, text filter, and log level.
    /// This is the single source of truth for structured log filtering logic.
    /// </summary>
    internal static List<TelemetryFilter> BuildFilters(IReadOnlyList<FieldTelemetryFilter> fieldFilters, string? filterText, LogLevel? logLevel)
    {
        var filters = fieldFilters.Cast<TelemetryFilter>().ToList();
        if (!string.IsNullOrWhiteSpace(filterText))
        {
            filters.Add(new FieldTelemetryFilter { Field = nameof(OtlpLogEntry.Message), Condition = FilterCondition.Contains, Value = filterText });
        }
        // If the log level is set and it is not the bottom level, which has no effect, then add a filter.
        if (logLevel != null && logLevel != Microsoft.Extensions.Logging.LogLevel.Trace)
        {
            filters.Add(new FieldTelemetryFilter { Field = nameof(OtlpLogEntry.Severity), Condition = FilterCondition.GreaterThanOrEqual, Value = logLevel.Value.ToString() });
        }

        return filters;
    }

    /// <summary>
    /// The log levels a user can select, in ascending order of severity.
    /// </summary>
    public static IReadOnlyList<LogLevel> SelectableLogLevels { get; } =
    [
        Microsoft.Extensions.Logging.LogLevel.Trace,
        Microsoft.Extensions.Logging.LogLevel.Debug,
        Microsoft.Extensions.Logging.LogLevel.Information,
        Microsoft.Extensions.Logging.LogLevel.Warning,
        Microsoft.Extensions.Logging.LogLevel.Error,
        Microsoft.Extensions.Logging.LogLevel.Critical
    ];

    /// <summary>
    /// Gets the log levels shown by a minimum log level and the enabled log level exclusions in <paramref name="filters"/>.
    /// </summary>
    public static HashSet<LogLevel> GetSelectedLogLevels(LogLevel? minimumLogLevel, IEnumerable<FieldTelemetryFilter> filters)
    {
        var excludedLogLevels = filters
            .Where(f => f.Enabled && IsLogLevelExclusion(f))
            .Select(f => ParseLogLevelName(f.Value)!.Value)
            .ToHashSet();

        return SelectableLogLevels
            .Where(level => level >= minimumLogLevel.GetValueOrDefault() && !excludedLogLevels.Contains(level))
            .ToHashSet();
    }

    /// <summary>
    /// Expresses a set of log levels with the existing filters: a minimum log level plus a <c>log.level</c> not-equal
    /// exclusion for each unselected level above it. For example, Warning and Critical is a minimum of Warning that
    /// excludes Error.
    /// </summary>
    /// <remarks>
    /// Reusing the minimum log level keeps the toolbar's level select in sync, and keeps the common case of a contiguous
    /// range, such as Error and Critical, free of extra filters. With no level selected, the minimum is Critical and
    /// Critical is excluded, so no logs match. Exclusions use the textual <c>log.level</c> field because the Filters
    /// dialog edits it as text, and every text condition it offers is supported for that field.
    /// </remarks>
    public static (LogLevel? MinimumLogLevel, List<FieldTelemetryFilter> Exclusions) CreateLogLevelFilters(IReadOnlySet<LogLevel> selectedLogLevels)
    {
        var minimumLogLevel = SelectableLogLevels.FirstOrDefault(selectedLogLevels.Contains, Microsoft.Extensions.Logging.LogLevel.Critical);
        var excludedLogLevels = SelectableLogLevels
            .Where(level => level >= minimumLogLevel && !selectedLogLevels.Contains(level))
            .ToList();

        if (minimumLogLevel != Microsoft.Extensions.Logging.LogLevel.Trace)
        {
            return (minimumLogLevel, excludedLogLevels.ConvertAll(CreateLogLevelExclusion));
        }

        // Trace is the lowest level, so as a minimum it's the same as no minimum. Without a minimum, logs with an
        // unspecified severity (None) would still match a partial selection, so exclude them too.
        if (excludedLogLevels.Count > 0)
        {
            excludedLogLevels.Add(Microsoft.Extensions.Logging.LogLevel.None);
        }

        return (null, excludedLogLevels.ConvertAll(CreateLogLevelExclusion));
    }

    private static FieldTelemetryFilter CreateLogLevelExclusion(LogLevel level) =>
        new() { Field = KnownStructuredLogFields.LevelField, Condition = FilterCondition.NotEqual, Value = level.ToString() };

    /// <summary>
    /// Gets whether <paramref name="filter"/> excludes exactly one log level, so it's reflected by, and replaced through,
    /// the level checkboxes.
    /// </summary>
    /// <remarks>
    /// Not contains is equivalent to not equal here because no level name contains another.
    /// </remarks>
    public static bool IsLogLevelExclusion(FieldTelemetryFilter filter) =>
        filter is { Field: KnownStructuredLogFields.LevelField, Condition: FilterCondition.NotEqual or FilterCondition.NotContains } &&
        ParseLogLevelName(filter.Value) is not null;

    // The repository compares log.level with the stored level name as case-insensitive text. Enum.TryParse would also
    // accept values such as "4" or " Error ", which the query doesn't treat as Error.
    private static LogLevel? ParseLogLevelName(string value) =>
        Enum.GetValues<LogLevel>().Cast<LogLevel?>().FirstOrDefault(level => string.Equals(level.ToString(), value, StringComparison.OrdinalIgnoreCase));

    public void ClearData()
    {
        _logs = null;
    }
}
