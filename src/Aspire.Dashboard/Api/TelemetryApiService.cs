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
internal sealed class TelemetryApiService
{
    private readonly Func<ITelemetryRepository> _repository;
    private ITelemetryRepository telemetryRepository => _repository();

    public TelemetryApiService(ITelemetryRepository repository)
        : this(() => repository)
    {
    }

    public TelemetryApiService(Func<ITelemetryRepository> repository)
    {
        _repository = repository;
    }

    private const int DefaultLimit = 200;
    private const int DefaultTraceLimit = 100;

    /// <summary>
    /// Gets spans in OTLP JSON format.
    /// Returns null if resource filter is specified but not found.
    /// Supports multiple resource names.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException"><paramref name="search"/> has a filter that can't match anything.</exception>
    public async Task<TelemetryApiResponse?> GetSpansAsync(string[]? resourceNames, string? traceId, bool? hasError, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Convert structured search qualifiers into TelemetryFilter objects for repository-level filtering.
        // This is done first so an invalid search is reported even when the resource doesn't exist.
        var spanFilters = new List<TelemetryFilter>();
        var searchTextFragments = TelemetrySearchFilters.AddSpanFilters(search, spanFilters);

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
    /// <exception cref="InvalidTelemetrySearchException"><paramref name="search"/> has a filter that can't match anything.</exception>
    public async Task<TelemetryApiResponse?> GetTracesAsync(string[]? resourceNames, bool? hasError, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Convert structured search qualifiers into TelemetryFilter objects for repository-level filtering.
        // This is done first so an invalid search is reported even when the resource doesn't exist.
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
        var searchTextFragments = TelemetrySearchFilters.AddSpanFilters(search, traceFilters);

        // Resolve resource keys for all specified resources
        var resources = telemetryRepository.GetResources();
        var resourceKeys = ResolveResourceKeys(resources, resourceNames);
        if (resourceKeys is null)
        {
            return null;
        }

        var effectiveLimit = limit ?? DefaultTraceLimit;
        var latestCount = Math.Max(effectiveLimit, 0);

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

        var spans = trace.Spans;
        if (spans.Count == 0)
        {
            return null;
        }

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
    /// <exception cref="InvalidTelemetrySearchException"><paramref name="search"/> has a filter that can't match anything.</exception>
    public async Task<TelemetryApiResponse?> GetLogsAsync(string[]? resourceNames, string? traceId, LogLevel? minimumSeverity, int? limit, CancellationToken cancellationToken, string? search = null)
    {
        // Build the filters first so an invalid search is reported even when the resource doesn't exist.
        var filters = CreateLogFilters(traceId, minimumSeverity, search, out var searchTextFragments);

        // Resolve resource keys for all specified resources
        var resources = telemetryRepository.GetResources();
        var resourceKeys = ResolveResourceKeys(resources, resourceNames);
        if (resourceKeys is null)
        {
            return null;
        }

        var effectiveLimit = limit ?? DefaultLimit;
        var latestCount = Math.Max(effectiveLimit, 0);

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
    /// Streams span updates as they arrive in OTLP JSON format.
    /// Supports multiple resource names.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException">
    /// <paramref name="search"/> has a filter that can't match anything. It is thrown by this call, not when enumeration starts.
    /// </exception>
    public IAsyncEnumerable<string> FollowSpansAsync(
        string[]? resourceNames,
        string? traceId,
        bool? hasError,
        string? search,
        CancellationToken cancellationToken = default)
    {
        // Parse the search here rather than in the iterator, whose body only runs once enumeration starts. By then the
        // endpoint has started the NDJSON response and can no longer return a 400 for an invalid search.
        List<TelemetryFilter> spanFilters = [];
        var searchTextFragments = TelemetrySearchFilters.AddSpanFilters(search, spanFilters);

        return FollowSpansCoreAsync(resourceNames, traceId, hasError, spanFilters, searchTextFragments, cancellationToken);
    }

    private async IAsyncEnumerable<string> FollowSpansCoreAsync(
        string[]? resourceNames,
        string? traceId,
        bool? hasError,
        List<TelemetryFilter> spanFilters,
        string[]? searchTextFragments,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Resolve resource keys, waiting for the resource to appear if it doesn't exist yet.
        // Throws OperationCanceledException if the client disconnects before the resource appears.
        var resourceKeys = await WaitForResourceKeysAsync(resourceNames, cancellationToken).ConfigureAwait(false);

        // Build the watch request with all filters pushed into the repository
        var watchRequest = new WatchSpansRequest
        {
            ResourceKeys = resourceKeys,
            Filters = spanFilters,
            TraceId = traceId,
            HasError = hasError,
            TextFragments = searchTextFragments
        };

        // Watch spans with filtering done inside the repository
        await foreach (var span in telemetryRepository.WatchSpansAsync(watchRequest, cancellationToken).ConfigureAwait(false))
        {
            // Use compact JSON for NDJSON streaming (no indentation)
            yield return TelemetryExportService.ConvertSpanToJson(span, logs: null, indent: false);
        }
    }

    /// <summary>
    /// Streams log updates as they arrive in OTLP JSON format.
    /// Supports multiple resource names.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException">
    /// <paramref name="search"/> has a filter that can't match anything. It is thrown by this call, not when enumeration starts.
    /// </exception>
    public IAsyncEnumerable<string> FollowLogsAsync(
        string[]? resourceNames,
        string? traceId,
        LogLevel? minimumSeverity,
        string? search,
        CancellationToken cancellationToken)
    {
        // Parse the search here rather than in the iterator, whose body only runs once enumeration starts. By then the
        // endpoint has started the NDJSON response and can no longer return a 400 for an invalid search.
        var filters = CreateLogFilters(traceId, minimumSeverity, search, out var searchTextFragments);

        return FollowLogsCoreAsync(resourceNames, filters, searchTextFragments, cancellationToken);
    }

    private async IAsyncEnumerable<string> FollowLogsCoreAsync(
        string[]? resourceNames,
        List<TelemetryFilter> filters,
        string[]? searchTextFragments,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Resolve resource keys, waiting for the resource to appear if it doesn't exist yet.
        // Throws OperationCanceledException if the client disconnects before the resource appears.
        var resourceKeys = await WaitForResourceKeysAsync(resourceNames, cancellationToken).ConfigureAwait(false);

        // Build the watch request with all filters pushed into the repository
        var watchRequest = new WatchLogsRequest
        {
            ResourceKeys = resourceKeys,
            Filters = filters,
            TextFragments = searchTextFragments
        };

        // Watch logs with filtering done inside the repository
        await foreach (var log in telemetryRepository.WatchLogsAsync(watchRequest, cancellationToken).ConfigureAwait(false))
        {
            var otlpData = TelemetryExportService.ConvertLogsToOtlpJson([log]);
            yield return JsonSerializer.Serialize(otlpData, OtlpJsonSerializerContext.DefaultContext.OtlpTelemetryDataJson);
        }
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
    /// Creates the filters for a log query or stream, and returns the search's text fragments.
    /// </summary>
    /// <exception cref="InvalidTelemetrySearchException"><paramref name="search"/> has a filter that can't match anything.</exception>
    private static List<TelemetryFilter> CreateLogFilters(string? traceId, LogLevel? minimumSeverity, string? search, out string[]? searchTextFragments)
    {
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

        AddMinimumSeverityFilter(filters, minimumSeverity);

        searchTextFragments = TelemetrySearchFilters.AddLogFilters(search, filters);
        return filters;
    }

    /// <summary>
    /// Adds a filter that keeps logs at or above <paramref name="minimumSeverity"/>. For example, <see cref="LogLevel.Error"/>
    /// keeps Error and Critical logs.
    /// </summary>
    private static void AddMinimumSeverityFilter(List<TelemetryFilter> filters, LogLevel? minimumSeverity)
    {
        // Trace is the lowest level, so it doesn't need a filter.
        if (minimumSeverity is { } level && level != LogLevel.Trace)
        {
            filters.Add(new FieldTelemetryFilter
            {
                Field = nameof(OtlpLogEntry.Severity),
                Value = level.ToString(),
                Condition = FilterCondition.GreaterThanOrEqual
            });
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
