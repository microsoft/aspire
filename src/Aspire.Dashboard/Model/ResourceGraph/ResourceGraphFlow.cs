// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Shared;
using Microsoft.Extensions.Localization;
using ResourceStrings = Aspire.Dashboard.Resources.Resources;

namespace Aspire.Dashboard.Model.ResourceGraph;

/// <summary>
/// How a resource graph draws the calls from one resource to another, as the health of the calls.
/// </summary>
public enum FlowSeverity
{
    Ok,
    Warning,
    Error
}

/// <summary>
/// A resource that the graph shows, to match with the resource that traces name.
/// </summary>
/// <param name="Id">The ID of the resource's node in the graph.</param>
/// <param name="DisplayName">The name shown for the resource.</param>
internal readonly record struct ResourceGraphFlowNode(string Id, string DisplayName);

/// <summary>
/// The calls from one resource of the graph to another, summarized from traces.
/// </summary>
public sealed class ResourceGraphFlowEdge
{
    public required string Source { get; init; }
    public required string SourceName { get; init; }
    public required string Target { get; init; }
    public required string TargetName { get; init; }
    public required int CallCount { get; init; }
    public required int ErrorCount { get; init; }
    public required double CallsPerMinute { get; init; }
    public required TimeSpan MedianDuration { get; init; }
    public required TimeSpan P95Duration { get; init; }
    public required TimeSpan MaxDuration { get; init; }
    public required bool IsAsync { get; init; }

    /// <summary>
    /// Gets a value indicating whether a call was made just now, which the graph shows as traffic moving along the edge.
    /// </summary>
    public required bool IsActive { get; init; }
    public required FlowSeverity Severity { get; init; }
    public required DateTime LastCallTime { get; init; }
    public required string LatestTraceId { get; init; }
    public string? LatestFailedTraceId { get; init; }

    public double ErrorRate => CallCount == 0 ? 0 : (double)ErrorCount / CallCount;
}

/// <summary>
/// The calls between the resources of the graph in a time window.
/// </summary>
internal sealed class ResourceGraphFlow
{
    public static ResourceGraphFlow Empty { get; } = new() { Edges = [], IsTruncated = false };

    public required IReadOnlyList<ResourceGraphFlowEdge> Edges { get; init; }

    /// <summary>
    /// Gets a value indicating whether the window had more calls than were summarized.
    /// </summary>
    public required bool IsTruncated { get; init; }

    /// <summary>
    /// Gets the time window the calls were summarized for, or <see langword="null"/> when nothing was loaded.
    /// </summary>
    public GraphFlowWindow? Window { get; init; }
}

// What the graph script needs to draw the flow. The edge's severity is a CSS class suffix there. The graph keeps drawing
// the calls that a refresh no longer has until the window changes, so it is told which window the calls are from.
internal sealed record GraphFlowDto(IReadOnlyList<GraphFlowEdgeDto> Edges, string? SelectedSource, string? SelectedTarget, string? Window);

internal sealed record GraphFlowEdgeDto(string Source, string Target, string Severity, bool IsAsync, bool IsActive, double CallsPerMinute, string Label, string Tooltip);

internal static class ResourceGraphFlowMapper
{
    // Most of the interest in a graph is in what is happening now. Traffic that stopped longer ago is drawn at rest.
    internal static TimeSpan ActiveInterval { get; } = TimeSpan.FromSeconds(10);

    // The calls to a resource this slow (at the 95th percentile) are worth a look.
    internal static TimeSpan SlowLatency { get; } = TimeSpan.FromSeconds(1);

    // Some failures in a window are noteworthy. When this share of the calls failed the edge is drawn as failing.
    internal const double FailingErrorRate = 0.1;

    // Bounds the work of a refresh to the newest calls between resources on the graph.
    internal const int MaxCallCount = 50_000;

    public static TimeSpan GetWindowDuration(GraphFlowWindow window) => window switch
    {
        GraphFlowWindow.OneMinute => TimeSpan.FromMinutes(1),
        GraphFlowWindow.FifteenMinutes => TimeSpan.FromMinutes(15),
        GraphFlowWindow.OneHour => TimeSpan.FromHours(1),
        _ => TimeSpan.FromMinutes(5)
    };

    public static string FormatWindow(GraphFlowWindow window) =>
        DurationFormatter.FormatDuration(GetWindowDuration(window), CultureInfo.CurrentCulture);

    public static FlowSeverity GetSeverity(int callCount, int errorCount, TimeSpan p95Duration)
    {
        if (callCount > 0 && (double)errorCount / callCount >= FailingErrorRate)
        {
            return FlowSeverity.Error;
        }

        return errorCount > 0 || p95Duration >= SlowLatency ? FlowSeverity.Warning : FlowSeverity.Ok;
    }

    /// <summary>
    /// Matches the calls that traces recorded with the resources of the graph. Calls to or from anything else, such as
    /// a resource the graph doesn't show, are left out.
    /// </summary>
    /// <param name="response">The calls that traces recorded.</param>
    /// <param name="nodes">The resources of the graph, by the resource that traces name.</param>
    /// <param name="now">The current time, or <see langword="null"/> for traces that aren't live, which have nothing active.</param>
    public static ResourceGraphFlow Map(GetResourceFlowResponse response, IReadOnlyDictionary<ResourceKey, ResourceGraphFlowNode> nodes, DateTime? now)
    {
        var edges = new List<ResourceGraphFlowEdge>(response.Edges.Count);
        foreach (var edge in response.Edges)
        {
            if (!nodes.TryGetValue(edge.Source.ResourceKey, out var source) ||
                !nodes.TryGetValue(edge.Target.ResourceKey, out var target) ||
                source.Id == target.Id)
            {
                continue;
            }

            edges.Add(new ResourceGraphFlowEdge
            {
                Source = source.Id,
                SourceName = source.DisplayName,
                Target = target.Id,
                TargetName = target.DisplayName,
                CallCount = edge.CallCount,
                ErrorCount = edge.ErrorCount,
                CallsPerMinute = edge.CallsPerMinute,
                MedianDuration = edge.MedianDuration,
                P95Duration = edge.P95Duration,
                MaxDuration = edge.MaxDuration,
                IsAsync = edge.IsAsync,
                IsActive = now is { } time && time - edge.LastCallTime <= ActiveInterval,
                Severity = GetSeverity(edge.CallCount, edge.ErrorCount, edge.P95Duration),
                LastCallTime = edge.LastCallTime,
                LatestTraceId = edge.LatestTraceId,
                LatestFailedTraceId = edge.LatestFailedTraceId
            });
        }

        return new ResourceGraphFlow { Edges = edges, IsTruncated = response.IsTruncated };
    }

    /// <summary>
    /// Reads the calls between resources in a time window and matches them with the resources of the graph.
    /// </summary>
    public static async Task<ResourceGraphFlow> LoadAsync(
        ITelemetryRepository repository,
        TimeProvider timeProvider,
        GraphFlowWindow window,
        IReadOnlyDictionary<ResourceKey, ResourceGraphFlowNode> nodes,
        CancellationToken cancellationToken)
    {
        var resourceKeys = nodes.Keys.ToArray();
        DateTime? activeTime = repository.IsReadOnly ? null : timeProvider.GetUtcNow().UtcDateTime;
        // A recording's last call can be an outgoing span with no corresponding server or consumer span.
        var end = activeTime ?? await repository.GetLatestResourceFlowCallTimeAsync(resourceKeys, cancellationToken).ConfigureAwait(false);
        if (end is null)
        {
            return ResourceGraphFlow.Empty;
        }

        // The end of the request is exclusive. Calls that started at the end of the window belong to it.
        var endTime = end.Value.AddTicks(1);
        var response = await repository.GetResourceFlowAsync(new GetResourceFlowRequest
        {
            ResourceKeys = resourceKeys,
            StartTime = endTime - GetWindowDuration(window),
            EndTime = endTime,
            MaxCallCount = MaxCallCount
        }, cancellationToken).ConfigureAwait(false);

        var flow = Map(response, nodes, activeTime);
        return new ResourceGraphFlow { Edges = flow.Edges, IsTruncated = flow.IsTruncated, Window = window };
    }

    /// <summary>
    /// Reads the calls that one trace made between resources and matches them with the resources of its graph.
    /// </summary>
    public static async Task<ResourceGraphFlow> LoadTraceAsync(
        ITelemetryRepository repository,
        OtlpTrace trace,
        IReadOnlyDictionary<ResourceKey, ResourceGraphFlowNode> nodes,
        CancellationToken cancellationToken)
    {
        // The window is every moment that the trace started a span, so that the trace is summarized however long it
        // took. The end of the request is exclusive. A call that started when the last span did belongs to the trace.
        var start = trace.Spans.Min(span => span.StartTime);
        var end = trace.Spans.Max(span => span.StartTime).AddTicks(1);
        var response = await repository.GetResourceFlowAsync(new GetResourceFlowRequest
        {
            ResourceKeys = [.. nodes.Keys],
            StartTime = start,
            EndTime = end,
            MaxCallCount = MaxCallCount,
            TraceId = trace.TraceId
        }, cancellationToken).ConfigureAwait(false);

        // A trace that was recorded has nothing active.
        return Map(response, nodes, now: null);
    }

    public static GraphFlowDto ToDto(ResourceGraphFlow flow, (string Source, string Target)? selected, IStringLocalizer<ResourceStrings> loc)
    {
        return CreateDto(flow, selected, edge => FormatDuration(edge.MedianDuration), edge => GetTooltip(edge, loc));
    }

    /// <summary>
    /// Creates what the graph needs to draw the calls of a trace. The calls of a trace are the calls that it made, so
    /// they have no rate and nothing to click.
    /// </summary>
    public static GraphFlowDto ToTraceDto(ResourceGraphFlow flow, IStringLocalizer<ResourceStrings> loc)
    {
        return CreateDto(flow, selected: null, edge => GetTraceLabel(edge, loc), edge => GetTraceTooltip(edge, loc));
    }

    private static GraphFlowDto CreateDto(ResourceGraphFlow flow, (string Source, string Target)? selected, Func<ResourceGraphFlowEdge, string> getLabel, Func<ResourceGraphFlowEdge, string> getTooltip)
    {
        var edges = new List<GraphFlowEdgeDto>(flow.Edges.Count);
        foreach (var edge in flow.Edges)
        {
            edges.Add(new GraphFlowEdgeDto(
                edge.Source,
                edge.Target,
                edge.Severity switch
                {
                    FlowSeverity.Error => "error",
                    FlowSeverity.Warning => "warning",
                    _ => "ok"
                },
                edge.IsAsync,
                edge.IsActive,
                edge.CallsPerMinute,
                getLabel(edge),
                getTooltip(edge)));
        }

        return new GraphFlowDto(edges, selected?.Source, selected?.Target, flow.Window?.ToString());
    }

    // A resource that calls another once shows how long the call took. When it calls more than once, the number of calls
    // says why the duration is the median.
    internal static string GetTraceLabel(ResourceGraphFlowEdge edge, IStringLocalizer<ResourceStrings> loc)
    {
        var duration = FormatDuration(edge.MedianDuration);
        return edge.CallCount > 1
            ? loc[nameof(ResourceStrings.GraphTraceFlowLabel), edge.CallCount.ToString("N0", CultureInfo.CurrentCulture), duration]
            : duration;
    }

    internal static string GetTraceTooltip(ResourceGraphFlowEdge edge, IStringLocalizer<ResourceStrings> loc)
    {
        var culture = CultureInfo.CurrentCulture;
        var lines = new List<string>
        {
            loc[nameof(ResourceStrings.GraphFlowTooltipTitle), edge.SourceName, edge.TargetName]
        };

        if (edge.CallCount == 1)
        {
            lines.Add(loc[nameof(ResourceStrings.GraphTraceFlowTooltipDuration), FormatDuration(edge.MedianDuration)]);
            if (edge.ErrorCount > 0)
            {
                lines.Add(loc[nameof(ResourceStrings.GraphTraceFlowTooltipFailedCall)]);
            }
        }
        else
        {
            lines.Add(loc[nameof(ResourceStrings.GraphTraceFlowTooltipCalls), edge.CallCount.ToString("N0", culture)]);
            if (edge.ErrorCount > 0)
            {
                lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipFailed), edge.ErrorCount.ToString("N0", culture), edge.ErrorRate.ToString("0.#%", culture)]);
            }

            lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipLatency), FormatDuration(edge.MedianDuration), FormatDuration(edge.P95Duration), FormatDuration(edge.MaxDuration)]);
        }

        if (edge.IsAsync)
        {
            lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipMessages)]);
        }

        return string.Join('\n', lines);
    }

    public static string GetTooltip(ResourceGraphFlowEdge edge, IStringLocalizer<ResourceStrings> loc)
    {
        var culture = CultureInfo.CurrentCulture;
        var lines = new List<string>
        {
            loc[nameof(ResourceStrings.GraphFlowTooltipTitle), edge.SourceName, edge.TargetName],
            loc[nameof(ResourceStrings.GraphFlowTooltipCalls), edge.CallCount.ToString("N0", culture), FormatRate(edge.CallsPerMinute)]
        };
        if (edge.ErrorCount > 0)
        {
            lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipFailed), edge.ErrorCount.ToString("N0", culture), edge.ErrorRate.ToString("0.#%", culture)]);
        }

        lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipLatency), FormatDuration(edge.MedianDuration), FormatDuration(edge.P95Duration), FormatDuration(edge.MaxDuration)]);
        if (edge.IsAsync)
        {
            lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipMessages)]);
        }

        lines.Add(loc[nameof(ResourceStrings.GraphFlowTooltipHint)]);
        return string.Join('\n', lines);
    }

    public static string FormatDuration(TimeSpan duration) => DurationFormatter.FormatDuration(duration, CultureInfo.CurrentCulture);

    // A few calls per minute are told apart from one, a busy edge doesn't need the decimals.
    public static string FormatRate(double callsPerMinute) =>
        callsPerMinute.ToString(callsPerMinute < 10 ? "0.#" : "0", CultureInfo.CurrentCulture);
}
