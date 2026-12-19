// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Microsoft.Extensions.Logging;

namespace Aspire.Dashboard.Components.Tests.Shared;

internal sealed class TestTelemetryRepository(ITelemetryRepository inner) : ITelemetryRepository
{
    public Func<GetLogsContext, CancellationToken, Task<PagedResult<LogSummary>>>? GetLogSummariesAsyncHandler { get; init; }
    public Func<List<ResourceKey>, int, bool, CancellationToken, Task<OverviewLogs>>? GetOverviewLogsAsyncHandler { get; init; }
    public Func<GetTracesRequest, CancellationToken, Task<GetTraceSummariesResponse>>? GetTraceSummariesAsyncHandler { get; init; }
    public Func<GetInstrumentRequest, CancellationToken, Task<OtlpInstrumentData?>>? GetInstrumentAsyncHandler { get; init; }
    public Func<GetRequestSpansRequest, CancellationToken, Task<GetRequestSpansResponse>>? GetRequestSpansAsyncHandler { get; init; }
    public Func<GetResourceFlowRequest, CancellationToken, Task<GetResourceFlowResponse>>? GetResourceFlowAsyncHandler { get; init; }
    public Action<Func<Task>>? OnNewLogsRegistered { get; init; }
    public Action<Func<Task>>? OnOverviewLogsRegistered { get; init; }
    public Action<Subscription>? OnNewResourcesSubscribed { get; init; }

    public bool IsReadOnly => inner.IsReadOnly;
    public bool HasReceivedTelemetry => inner.HasReceivedTelemetry;
    public bool HasDisplayedMaxLogLimitMessage { get => inner.HasDisplayedMaxLogLimitMessage; set => inner.HasDisplayedMaxLogLimitMessage = value; }
    public DashboardMessageBarReference? MaxLogLimitMessage { get => inner.MaxLogLimitMessage; set => inner.MaxLogLimitMessage = value; }
    public bool HasDisplayedMaxTraceLimitMessage { get => inner.HasDisplayedMaxTraceLimitMessage; set => inner.HasDisplayedMaxTraceLimitMessage = value; }
    public DashboardMessageBarReference? MaxTraceLimitMessage { get => inner.MaxTraceLimitMessage; set => inner.MaxTraceLimitMessage = value; }

    public List<OtlpResource> GetResources(bool includeUninstrumentedPeers = false) => inner.GetResources(includeUninstrumentedPeers);
    public List<OtlpResource> GetResourcesByName(string name, bool includeUninstrumentedPeers = false) => inner.GetResourcesByName(name, includeUninstrumentedPeers);
    public OtlpResource? GetResourceByCompositeName(string compositeName) => inner.GetResourceByCompositeName(compositeName);
    public OtlpResource? GetResource(ResourceKey key) => inner.GetResource(key);
    public List<OtlpResource> GetResources(ResourceKey key, bool includeUninstrumentedPeers = false) => inner.GetResources(key, includeUninstrumentedPeers);
    public Dictionary<ResourceKey, ResourceSignalAvailability> GetResourceSignalAvailability() => inner.GetResourceSignalAvailability();
    public Dictionary<ResourceKey, int> GetResourceUnviewedErrorLogsCount() => inner.GetResourceUnviewedErrorLogsCount();
    public void MarkViewedErrorLogs(ResourceKey? key) => inner.MarkViewedErrorLogs(key);

    public Subscription OnNewResources(Func<Task> callback)
    {
        var subscription = inner.OnNewResources(callback);
        OnNewResourcesSubscribed?.Invoke(subscription);
        return subscription;
    }
    public Subscription OnNewLogs(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback)
    {
        OnNewLogsRegistered?.Invoke(callback);
        if (resourceKey is not null && subscriptionType == SubscriptionType.Other)
        {
            OnOverviewLogsRegistered?.Invoke(callback);
        }
        return inner.OnNewLogs(resourceKey, subscriptionType, callback);
    }
    public Subscription OnNewMetrics(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback) => inner.OnNewMetrics(resourceKey, subscriptionType, callback);
    public Subscription OnNewTraces(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback) => inner.OnNewTraces(resourceKey, subscriptionType, callback);

    public Task<PagedResult<OtlpLogEntry>> GetLogsAsync(GetLogsContext context, CancellationToken cancellationToken) => inner.GetLogsAsync(context, cancellationToken);
    public Task<PagedResult<LogSummary>> GetLogSummariesAsync(GetLogsContext context, CancellationToken cancellationToken) =>
        GetLogSummariesAsyncHandler?.Invoke(context, cancellationToken) ?? inner.GetLogSummariesAsync(context, cancellationToken);
    public Task<Dictionary<LogLevel, int>> GetLogLevelCountsAsync(GetLogsContext context, CancellationToken cancellationToken) => inner.GetLogLevelCountsAsync(context, cancellationToken);
    public Task<OverviewLogs> GetOverviewLogsAsync(List<ResourceKey> resourceKeys, int recentCount, bool errorsOnly, CancellationToken cancellationToken) =>
        GetOverviewLogsAsyncHandler?.Invoke(resourceKeys, recentCount, errorsOnly, cancellationToken) ?? inner.GetOverviewLogsAsync(resourceKeys, recentCount, errorsOnly, cancellationToken);
    public OtlpLogEntry? GetLog(long logId) => inner.GetLog(logId);
    public Task<List<OtlpLogEntry>> GetLogsForSpanAsync(string traceId, string spanId, CancellationToken cancellationToken) => inner.GetLogsForSpanAsync(traceId, spanId, cancellationToken);
    public Task<List<OtlpLogEntry>> GetLogsForTraceAsync(string traceId, CancellationToken cancellationToken) => inner.GetLogsForTraceAsync(traceId, cancellationToken);
    public Task<List<string>> GetLogPropertyKeysAsync(ResourceKey? resourceKey, CancellationToken cancellationToken) => inner.GetLogPropertyKeysAsync(resourceKey, cancellationToken);
    public Task<List<string>> GetTracePropertyKeysAsync(ResourceKey? resourceKey, CancellationToken cancellationToken) => inner.GetTracePropertyKeysAsync(resourceKey, cancellationToken);
    public Task<GetTracesResponse> GetTracesAsync(GetTracesRequest context, CancellationToken cancellationToken) => inner.GetTracesAsync(context, cancellationToken);
    public Task<GetTraceSummariesResponse> GetTraceSummariesAsync(GetTracesRequest context, CancellationToken cancellationToken) =>
        GetTraceSummariesAsyncHandler?.Invoke(context, cancellationToken) ?? inner.GetTraceSummariesAsync(context, cancellationToken);
    public Task<GetSpansResponse> GetSpansAsync(GetSpansRequest context, CancellationToken cancellationToken) => inner.GetSpansAsync(context, cancellationToken);
    public Task<GetRequestSpansResponse> GetRequestSpansAsync(GetRequestSpansRequest request, CancellationToken cancellationToken) =>
        GetRequestSpansAsyncHandler?.Invoke(request, cancellationToken) ?? inner.GetRequestSpansAsync(request, cancellationToken);
    public Task<GetResourceFlowResponse> GetResourceFlowAsync(GetResourceFlowRequest request, CancellationToken cancellationToken) =>
        GetResourceFlowAsyncHandler?.Invoke(request, cancellationToken) ?? inner.GetResourceFlowAsync(request, cancellationToken);
    public Task<DateTime?> GetLatestResourceFlowCallTimeAsync(IReadOnlyList<ResourceKey> resourceKeys, CancellationToken cancellationToken) =>
        inner.GetLatestResourceFlowCallTimeAsync(resourceKeys, cancellationToken);
    public Task<Dictionary<string, int>> GetTraceFieldValuesAsync(string attributeName, CancellationToken cancellationToken) => inner.GetTraceFieldValuesAsync(attributeName, cancellationToken);
    public Task<Dictionary<string, int>> GetLogsFieldValuesAsync(string attributeName, CancellationToken cancellationToken) => inner.GetLogsFieldValuesAsync(attributeName, cancellationToken);
    public bool HasUpdatedTrace(OtlpTrace trace) => inner.HasUpdatedTrace(trace);
    public OtlpTrace? GetTrace(string traceId) => inner.GetTrace(traceId);
    public OtlpSpan? GetSpan(string traceId, string spanId) => inner.GetSpan(traceId, spanId);
    public OtlpResource? GetPeerResource(OtlpSpan span) => inner.GetPeerResource(span);
    public List<OtlpInstrumentSummary> GetInstrumentSummaries(ResourceKey key) => inner.GetInstrumentSummaries(key);
    public OtlpInstrumentSummary? GetInstrumentSummary(ResourceKey resourceKey, string meterName, string instrumentName) => inner.GetInstrumentSummary(resourceKey, meterName, instrumentName);
    public Task<OtlpInstrumentData?> GetInstrumentAsync(GetInstrumentRequest request, CancellationToken cancellationToken) =>
        GetInstrumentAsyncHandler?.Invoke(request, cancellationToken) ?? inner.GetInstrumentAsync(request, cancellationToken);
    public DateTime? GetInstrumentLatestEndTime(ResourceKey resourceKey, string meterName, string instrumentName) => inner.GetInstrumentLatestEndTime(resourceKey, meterName, instrumentName);

    public IAsyncEnumerable<OtlpSpan> WatchSpansAsync(WatchSpansRequest request, CancellationToken cancellationToken) => inner.WatchSpansAsync(request, cancellationToken);
    public IAsyncEnumerable<OtlpLogEntry> WatchLogsAsync(WatchLogsRequest request, CancellationToken cancellationToken) => inner.WatchLogsAsync(request, cancellationToken);

    public void Dispose()
    {
    }
}
