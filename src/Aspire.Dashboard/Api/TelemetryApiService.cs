// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Otlp.Serialization;

namespace Aspire.Dashboard.Api;

/// <summary>
/// Handles telemetry API requests, returning data in OTLP JSON format.
/// </summary>
internal sealed class TelemetryApiService(ITelemetryRepository telemetryRepository)
{
    private const int DefaultLimit = 200;
    private const int DefaultTraceLimit = 100;

    /// <summary>
    /// Gets spans in OTLP JSON format.
    /// Returns null if resource filter is specified but not found.
    /// Supports multiple resource names.
    /// </summary>
    public async Task<TelemetryApiResponse?> GetSpansAsync(string[]? resourceNames, string? traceId, bool? hasError, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Resolve resource keys for all specified resources
        var resources = telemetryRepository.GetResources();
        var resourceKeys = ResolveResourceKeys(resources, resourceNames);
        if (resourceKeys is null)
        {
            return null;
        }

        var effectiveLimit = limit ?? DefaultLimit;
        // A zero or negative limit returns no items, which matches taking a tail of that size.
        var latestCount = Math.Max(effectiveLimit, 0);

        // Convert structured search qualifiers into TelemetryFilter objects for repository-level filtering
        var spanFilters = new List<TelemetryFilter>();
        var searchTextFragments = ParseAndApplySearchFilters(search, spanFilters, AddSpanFiltersFromQualifiers, key => ResolveSpanFieldKey(key) is not null);

        // Get the most recent spans for all resource keys (empty list means no filter / all resources).
        // The repository selects the tail so only the returned spans and their traces are materialized.
        var result = await telemetryRepository.GetSpansAsync(new GetSpansRequest
        {
            ResourceKeys = resourceKeys,
            StartIndex = 0,
            Count = latestCount,
            LatestItemCount = latestCount,
            Filters = spanFilters,
            TraceId = traceId,
            HasError = hasError,
            TextFragments = searchTextFragments
        }, cancellationToken).ConfigureAwait(false);
        var spans = result.PagedResult.Items;

        var otlpData = TelemetryExportService.ConvertSpansToOtlpJson(spans);

        return new TelemetryApiResponse
        {
            Data = otlpData,
            TotalCount = result.PagedResult.TotalItemCount,
            ReturnedCount = spans.Count
        };
    }

    /// <summary>
    /// Gets traces in OTLP JSON format (grouped by trace).
    /// Returns null if resource filter is specified but not found.
    /// Supports multiple resource names.
    /// </summary>
    public async Task<TelemetryApiResponse?> GetTracesAsync(string[]? resourceNames, bool? hasError, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Resolve resource keys for all specified resources
        var resources = telemetryRepository.GetResources();
        var resourceKeys = ResolveResourceKeys(resources, resourceNames);
        if (resourceKeys is null)
        {
            return null;
        }

        var effectiveLimit = limit ?? DefaultTraceLimit;
        var latestCount = Math.Max(effectiveLimit, 0);

        // Convert structured search qualifiers into TelemetryFilter objects for repository-level filtering
        var traceFilters = new List<TelemetryFilter>();
        if (hasError is not null)
        {
            traceFilters.Add(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.StatusField,
                Value = nameof(OtlpSpanStatusCode.Error),
                Condition = hasError.Value ? FilterCondition.Equals : FilterCondition.NotEqual
            });
        }
        var searchTextFragments = ParseAndApplySearchFilters(search, traceFilters, AddSpanFiltersFromQualifiers, key => ResolveSpanFieldKey(key) is not null);

        // Get the most recent traces for all resource keys (empty list means no filter / all resources).
        // The repository selects the tail so only the returned traces are materialized.
        var result = await telemetryRepository.GetTracesAsync(new GetTracesRequest
        {
            ResourceKeys = resourceKeys,
            StartIndex = 0,
            Count = latestCount,
            LatestItemCount = latestCount,
            Filters = traceFilters,
            TextFragments = searchTextFragments
        }, cancellationToken).ConfigureAwait(false);
        var traces = result.PagedResult.Items;
        var totalCount = result.PagedResult.TotalItemCount;

        var spans = traces.SelectMany(t => t.Spans).ToList();
        var returnedCount = traces.Count;

        var otlpData = TelemetryExportService.ConvertSpansToOtlpJson(spans);

        return new TelemetryApiResponse
        {
            Data = otlpData,
            TotalCount = totalCount,
            ReturnedCount = returnedCount
        };
    }

    /// <summary>
    /// Gets a specific trace by ID with all spans in OTLP format.
    /// Returns null if trace not found.
    /// </summary>
    public TelemetryApiResponse? GetTrace(string traceId)
    {
        var trace = telemetryRepository.GetTrace(traceId);
        if (trace is null)
        {
            return null;
        }

        var spans = trace.Spans.ToList();

        var otlpData = TelemetryExportService.ConvertSpansToOtlpJson(spans);

        return new TelemetryApiResponse
        {
            Data = otlpData,
            TotalCount = spans.Count,
            ReturnedCount = spans.Count
        };
    }

    /// <summary>
    /// Gets logs in OTLP JSON format.
    /// Returns null if resource filter is specified but not found.
    /// Supports multiple resource names.
    /// </summary>
    public async Task<TelemetryApiResponse?> GetLogsAsync(string[]? resourceNames, string? traceId, string? severity, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Resolve resource keys for all specified resources
        var resources = telemetryRepository.GetResources();
        var resourceKeys = ResolveResourceKeys(resources, resourceNames);
        if (resourceKeys is null)
        {
            return null;
        }

        var effectiveLimit = limit ?? DefaultLimit;
        var latestCount = Math.Max(effectiveLimit, 0);

        var filters = new List<TelemetryFilter>();

        if (!string.IsNullOrEmpty(traceId))
        {
            filters.Add(new FieldTelemetryFilter
            {
                Field = KnownStructuredLogFields.TraceIdField,
                Value = traceId,
                Condition = FilterCondition.Contains
            });
        }

        // Severity filter uses GreaterThanOrEqual - e.g., "error" returns Error and Critical
        if (!string.IsNullOrEmpty(severity) && Enum.TryParse<LogLevel>(severity, ignoreCase: true, out var logLevel))
        {
            // Trace is the lowest level, so no filter needed for it
            if (logLevel != LogLevel.Trace)
            {
                filters.Add(new FieldTelemetryFilter
                {
                    Field = nameof(OtlpLogEntry.Severity),
                    Value = logLevel.ToString(),
                    Condition = FilterCondition.GreaterThanOrEqual
                });
            }
        }

        var searchTextFragments = ParseAndApplySearchFilters(search, filters, AddLogFiltersFromQualifiers, key => ResolveLogFieldKey(key) is not null);

        // Get the most recent logs for all resource keys (empty list means no filter / all resources).
        // The repository selects the tail so only the returned logs are materialized.
        var result = await telemetryRepository.GetLogsAsync(new GetLogsContext
        {
            ResourceKeys = resourceKeys,
            StartIndex = 0,
            Count = latestCount,
            LatestItemCount = latestCount,
            Filters = filters,
            TextFragments = searchTextFragments
        }, cancellationToken).ConfigureAwait(false);

        var logs = result.Items;

        var otlpData = TelemetryExportService.ConvertLogsToOtlpJson(logs);

        return new TelemetryApiResponse
        {
            Data = otlpData,
            TotalCount = result.TotalItemCount,
            ReturnedCount = logs.Count
        };
    }

    /// <summary>
    /// Watches span updates in OTLP JSON format.
    /// Supports multiple resource names. If a named resource doesn't exist yet, the watch waits for it to appear while it's read.
    /// The caller reads and disposes the watch.
    /// </summary>
    public async Task<TelemetryWatch<string>> FollowSpansAsync(
        string[]? resourceNames,
        string? traceId,
        bool? hasError,
        string? search,
        CancellationToken cancellationToken = default)
    {
        // Convert structured search qualifiers into TelemetryFilter objects for per-span filtering
        List<TelemetryFilter> spanFilters = [];
        var searchTextFragments = ParseAndApplySearchFilters(search, spanFilters, AddSpanFiltersFromQualifiers, key => ResolveSpanFieldKey(key) is not null);

        // Watch spans with filtering done inside the repository.
        // Use compact JSON for NDJSON streaming (no indentation).
        var watch = await FollowAsync(
            resourceNames,
            (resourceKeys, ct) => telemetryRepository.WatchSpansAsync(new WatchSpansRequest
            {
                ResourceKeys = resourceKeys,
                Filters = spanFilters,
                TraceId = traceId,
                HasError = hasError,
                TextFragments = searchTextFragments
            }, ct),
            cancellationToken).ConfigureAwait(false);
        return watch.Select(span => TelemetryExportService.ConvertSpanToJson(span, logs: null, indent: false));
    }

    /// <summary>
    /// Watches log updates in OTLP JSON format.
    /// Supports multiple resource names. If a named resource doesn't exist yet, the watch waits for it to appear while it's read.
    /// The caller reads and disposes the watch.
    /// </summary>
    public async Task<TelemetryWatch<string>> FollowLogsAsync(
        string[]? resourceNames,
        string? traceId,
        string? severity,
        string? search,
        CancellationToken cancellationToken)
    {
        // Build filters
        var filters = new List<TelemetryFilter>();

        if (!string.IsNullOrEmpty(traceId))
        {
            filters.Add(new FieldTelemetryFilter
            {
                Field = KnownStructuredLogFields.TraceIdField,
                Value = traceId,
                Condition = FilterCondition.Contains
            });
        }

        if (!string.IsNullOrEmpty(severity) && Enum.TryParse<LogLevel>(severity, ignoreCase: true, out var parsedLevel))
        {
            // Trace is the lowest level, so no filter needed for it
            if (parsedLevel != LogLevel.Trace)
            {
                filters.Add(new FieldTelemetryFilter
                {
                    Field = nameof(OtlpLogEntry.Severity),
                    Value = parsedLevel.ToString(),
                    Condition = FilterCondition.GreaterThanOrEqual
                });
            }
        }

        var searchTextFragments = ParseAndApplySearchFilters(search, filters, AddLogFiltersFromQualifiers, key => ResolveLogFieldKey(key) is not null);

        // Watch logs with filtering done inside the repository
        var watch = await FollowAsync(
            resourceNames,
            (resourceKeys, ct) => telemetryRepository.WatchLogsAsync(new WatchLogsRequest
            {
                ResourceKeys = resourceKeys,
                Filters = filters,
                TextFragments = searchTextFragments
            }, ct),
            cancellationToken).ConfigureAwait(false);
        return watch.Select(log =>
        {
            var otlpData = TelemetryExportService.ConvertLogsToOtlpJson([log]);
            return JsonSerializer.Serialize(otlpData, OtlpJsonSerializerContext.DefaultContext.OtlpTelemetryDataJson);
        });
    }

    /// <summary>
    /// Gets the list of available resources that have telemetry data.
    /// </summary>
    public ResourceInfoJson[] GetResources()
    {
        var resources = telemetryRepository.GetResources();
        return resources
            .Where(r => !r.UninstrumentedPeer) // Exclude uninstrumented peers
            .Select(r => new ResourceInfoJson
            {
                Name = r.ResourceName,
                InstanceId = r.InstanceId,
                DisplayName = r.ResourceKey.GetCompositeName(),
                HasLogs = r.HasLogs,
                HasTraces = r.HasTraces,
                HasMetrics = r.HasMetrics
            })
            .ToArray();
    }

    /// <summary>
    /// Parses the search string and appends the resulting qualifier-based filters to <paramref name="filters"/>.
    /// Returns the extracted free-text fragments, or null if no search text was provided.
    /// </summary>
    private static string[]? ParseAndApplySearchFilters(
        string? search,
        List<TelemetryFilter> filters,
        Action<SearchFilter, List<TelemetryFilter>> addFilters,
        Func<string, bool> isKnownKey)
    {
        if (!string.IsNullOrEmpty(search))
        {
            var parsedSearch = SearchTextParser.ParseSearch(search, isKnownKey);
            if (!parsedSearch.IsEmpty)
            {
                addFilters(parsedSearch, filters);
                return parsedSearch.TextFragments;
            }
        }

        return null;
    }

    /// <summary>
    /// Converts search qualifiers into <see cref="FieldTelemetryFilter"/> objects for log filtering.
    /// Maps user-facing qualifier keys (e.g., "severity", "message") to internal field constants.
    /// Attribute qualifiers (@-prefixed) pass the key directly for attribute fallback lookup.
    /// </summary>
    private static void AddLogFiltersFromQualifiers(SearchFilter parsedSearch, List<TelemetryFilter> filters)
    {
        foreach (var qualifier in parsedSearch.Qualifiers)
        {
            var field = qualifier.IsAttribute ? qualifier.Key : ResolveLogFieldKey(qualifier.Key);
            if (field is null)
            {
                // Unknown bare qualifier key — skip (treated as text at a higher level if needed)
                continue;
            }

            filters.Add(new FieldTelemetryFilter
            {
                Field = field,
                Value = qualifier.Value,
                Condition = ToFilterCondition(qualifier.Operator, negated: false)
            });
        }

        foreach (var qualifier in parsedSearch.NegatedQualifiers)
        {
            var field = qualifier.IsAttribute ? qualifier.Key : ResolveLogFieldKey(qualifier.Key);
            if (field is null)
            {
                continue;
            }

            filters.Add(new FieldTelemetryFilter
            {
                Field = field,
                Value = qualifier.Value,
                Condition = ToFilterCondition(qualifier.Operator, negated: true)
            });
        }
    }

    /// <summary>
    /// Converts search qualifiers into <see cref="FieldTelemetryFilter"/> objects for span/trace filtering.
    /// Maps user-facing qualifier keys (e.g., "status", "duration") to internal field constants.
    /// Attribute qualifiers (@-prefixed) pass the key directly for attribute fallback lookup.
    /// </summary>
    private static void AddSpanFiltersFromQualifiers(SearchFilter parsedSearch, List<TelemetryFilter> filters)
    {
        foreach (var qualifier in parsedSearch.Qualifiers)
        {
            var field = qualifier.IsAttribute ? qualifier.Key : ResolveSpanFieldKey(qualifier.Key);
            if (field is null)
            {
                continue;
            }

            filters.Add(new FieldTelemetryFilter
            {
                Field = field,
                Value = qualifier.Value,
                Condition = ToFilterCondition(qualifier.Operator, negated: false)
            });
        }

        foreach (var qualifier in parsedSearch.NegatedQualifiers)
        {
            var field = qualifier.IsAttribute ? qualifier.Key : ResolveSpanFieldKey(qualifier.Key);
            if (field is null)
            {
                continue;
            }

            filters.Add(new FieldTelemetryFilter
            {
                Field = field,
                Value = qualifier.Value,
                Condition = ToFilterCondition(qualifier.Operator, negated: true)
            });
        }
    }

    /// <summary>
    /// Maps user-facing log qualifier key names to internal field constants used by
    /// <see cref="OtlpLogEntry.GetFieldValue"/>. Returns null for unrecognized keys.
    /// </summary>
    private static string? ResolveLogFieldKey(string key) => key switch
    {
        "severity" or "level" => KnownStructuredLogFields.LevelField,
        "resource" => KnownResourceFields.ServiceNameField,
        "scope" or "category" => KnownStructuredLogFields.CategoryField,
        "message" or "msg" => KnownStructuredLogFields.MessageField,
        "trace-id" or "traceid" => KnownStructuredLogFields.TraceIdField,
        "span-id" or "spanid" => KnownStructuredLogFields.SpanIdField,
        "event" => KnownStructuredLogFields.EventNameField,
        "timestamp" => KnownStructuredLogFields.TimestampField,
        _ => null
    };

    /// <summary>
    /// Maps user-facing span qualifier key names to internal field constants used by
    /// <see cref="OtlpSpan.GetFieldValue"/>. Returns null for unrecognized keys.
    /// </summary>
    private static string? ResolveSpanFieldKey(string key) => key switch
    {
        "name" => KnownTraceFields.NameField,
        "resource" => KnownResourceFields.ServiceNameField,
        "scope" or "source" => KnownSourceFields.NameField,
        "status" => KnownTraceFields.StatusField,
        "kind" => KnownTraceFields.KindField,
        "trace-id" or "traceid" => KnownTraceFields.TraceIdField,
        "span-id" or "spanid" => KnownTraceFields.SpanIdField,
        "duration" => KnownTraceFields.DurationField,
        "timestamp" => KnownTraceFields.TimestampField,
        _ => null
    };

    /// <summary>
    /// Maps a <see cref="ComparisonOperator"/> to the corresponding <see cref="FilterCondition"/>,
    /// inverting the logic when the qualifier is negated.
    /// </summary>
    private static FilterCondition ToFilterCondition(ComparisonOperator op, bool negated) => (op, negated) switch
    {
        (ComparisonOperator.Contains, false) => FilterCondition.Contains,
        (ComparisonOperator.Contains, true) => FilterCondition.NotContains,
        (ComparisonOperator.GreaterThan, false) => FilterCondition.GreaterThan,
        (ComparisonOperator.GreaterThan, true) => FilterCondition.LessThanOrEqual,
        (ComparisonOperator.GreaterThanOrEqual, false) => FilterCondition.GreaterThanOrEqual,
        (ComparisonOperator.GreaterThanOrEqual, true) => FilterCondition.LessThan,
        (ComparisonOperator.LessThan, false) => FilterCondition.LessThan,
        (ComparisonOperator.LessThan, true) => FilterCondition.GreaterThanOrEqual,
        (ComparisonOperator.LessThanOrEqual, false) => FilterCondition.LessThanOrEqual,
        (ComparisonOperator.LessThanOrEqual, true) => FilterCondition.GreaterThan,
        _ => FilterCondition.Contains
    };

    /// <summary>
    /// Creates a follow watch for the named resources.
    /// </summary>
    /// <remarks>
    /// When the resources already exist, the repository watch is created before this returns, so a failed snapshot query
    /// reaches the caller before it sends response headers. When a resource hasn't appeared yet, the returned watch waits
    /// for it while it's read. The caller can then send headers right away instead of holding them until telemetry
    /// arrives, which might never happen on an idle app.
    /// </remarks>
    private async Task<TelemetryWatch<T>> FollowAsync<T>(
        string[]? resourceNames,
        Func<List<ResourceKey>, CancellationToken, Task<TelemetryWatch<T>>> createWatch,
        CancellationToken cancellationToken)
    {
        if (ResolveResourceKeys(telemetryRepository.GetResources(), resourceNames) is { } resourceKeys)
        {
            return await createWatch(resourceKeys, cancellationToken).ConfigureAwait(false);
        }

        // The inner watch is disposed by the iterator when the reader stops enumerating, so disposing this watch has nothing to do.
        return new TelemetryWatch<T>(WaitForResourcesAndReadAsync(resourceNames, createWatch, CancellationToken.None), static () => { });
    }

    private async IAsyncEnumerable<T> WaitForResourcesAndReadAsync<T>(
        string[]? resourceNames,
        Func<List<ResourceKey>, CancellationToken, Task<TelemetryWatch<T>>> createWatch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Throws OperationCanceledException if the client disconnects before the resource appears.
        var resourceKeys = await WaitForResourceKeysAsync(resourceNames, cancellationToken).ConfigureAwait(false);
        using var watch = await createWatch(resourceKeys, cancellationToken).ConfigureAwait(false);
        await foreach (var item in watch.Items.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Resolves resource names to ResourceKeys, waiting for the resources to appear if they
    /// don't exist yet. This enables streaming subscriptions started before telemetry arrives
    /// to pick up data once the resource is first seen.
    /// Throws OperationCanceledException if cancellation is triggered before the resources appear.
    /// </summary>
    private async Task<List<ResourceKey>> WaitForResourceKeysAsync(string[]? resourceNames, CancellationToken cancellationToken)
    {
        if (resourceNames is null || resourceNames.Length == 0)
        {
            // No filter - return immediately without allocating a channel or subscription.
            return [];
        }

        // Subscribe before the first check so no notification can be missed between
        // GetResources() and the subscription registration.
        var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        using var subscription = telemetryRepository.OnNewResources(() =>
        {
            signal.Writer.TryWrite(true);
            return Task.CompletedTask;
        });

        while (true)
        {
            var resources = telemetryRepository.GetResources();
            if (ResolveResourceKeys(resources, resourceNames) is { } result)
            {
                return result;
            }

            await signal.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves resource names to ResourceKeys.
    /// Returns null if any specified resource is not found.
    /// Returns an empty list when no resource filter is specified (meaning all resources).
    /// </summary>
    private static List<ResourceKey>? ResolveResourceKeys(IReadOnlyList<OtlpResource> resources, string[]? resourceNames)
    {
        if (resourceNames is null || resourceNames.Length == 0)
        {
            return [];
        }

        var keys = new List<ResourceKey>();
        foreach (var resourceName in resourceNames)
        {
            if (!TryResolveResourceForTelemetry(resources, resourceName, out var resourceKey))
            {
                return null;
            }
            if (resourceKey is { } key)
            {
                keys.Add(key);
            }
        }
        return keys;
    }

    /// <summary>
    /// Tries to resolve a resource name for telemetry queries.
    /// Returns true if no resource was specified or if the resource was found.
    /// </summary>
    private static bool TryResolveResourceForTelemetry(
        IReadOnlyList<OtlpResource> resources,
        string? resourceName,
        out ResourceKey? resourceKey)
    {
        if (string.IsNullOrWhiteSpace(resourceName) || string.Equals(resourceName, "null", StringComparison.OrdinalIgnoreCase))
        {
            resourceKey = null;
            return true;
        }

        var matches = OtlpHelpers.ResolveResourceNameMatches(resourceName, resources);
        if (matches.Count == 1)
        {
            resourceKey = matches[0].ResourceKey;
            return true;
        }

        resourceKey = null;
        return false;
    }
}
