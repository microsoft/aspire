// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Serialization;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class DashboardJsonSerializerContextTests
{
    [Fact]
    public void PlotlyTraceArray_UsesGeneratedMetadata()
    {
        var value = new[]
        {
            new PlotlyTrace
            {
                Name = "requests",
                X = [new DateTimeOffset(2026, 8, 23, 1, 2, 3, TimeSpan.Zero)],
                Y = [1.5, null],
                Tooltips = ["request", null],
                TraceData = [new PlotlyTraceData("trace-id", "span-id")]
            }
        };

        var json = JsonSerializer.Serialize(
            value,
            DashboardJsonSerializerContext.Default.PlotlyTraceArray);

        Assert.Equal(
            """[{"name":"requests","x":["2026-08-23T01:02:03+00:00"],"y":[1.5,null],"tooltips":["request",null],"traceData":[{"traceId":"trace-id","spanId":"span-id"}]}]""",
            json);
    }

    [Fact]
    public void GraphFlow_UsesGeneratedMetadata()
    {
        var value = new GraphFlowDto(
            [new GraphFlowEdgeDto("frontend", "api", "warning", IsAsync: true, IsActive: false, CallsPerMinute: 12.5, "42ms", "frontend to api\n2 calls")],
            SelectedSource: "frontend",
            SelectedTarget: "api",
            Window: "FiveMinutes");

        var json = JsonSerializer.Serialize(value, DashboardJsonSerializerContext.Default.GraphFlowDto);

        Assert.Equal(
            """{"edges":[{"source":"frontend","target":"api","severity":"warning","isAsync":true,"isActive":false,"callsPerMinute":12.5,"label":"42ms","tooltip":"frontend to api\n2 calls"}],"selectedSource":"frontend","selectedTarget":"api","window":"FiveMinutes"}""",
            json);
    }

    [Fact]
    public void MetricTableIndices_UsesGeneratedMetadata()
    {
        var json = JsonSerializer.Serialize(
            new List<int> { 1, 3 },
            DashboardJsonSerializerContext.Default.ListInt32);

        Assert.Equal("[1,3]", json);
    }

    [Theory]
    [InlineData(typeof(TerminalViewOptions))]
    [InlineData(typeof(TerminalToolbarState))]
    [InlineData(typeof(TerminalSizePreset[]))]
    [InlineData(typeof(AspireKeyboardShortcut))]
    public void TerminalInteropType_UsesGeneratedMetadata(Type interopType)
    {
        Assert.NotNull(DashboardJsonSerializerContext.Default.GetTypeInfo(interopType));
    }

    [Fact]
    public void TerminalToolbarState_RoundTripsMetadataAndPalette()
    {
        var value = new TerminalToolbarState
        {
            TerminalId = 1,
            Generation = 2,
            Connected = true,
            Title = "build",
            WorkingDirectory = "/work/app",
            WorkingDirectoryUri = "file:///work/app",
            ProgressState = "normal",
            ProgressPercentage = 42,
            Palette = "light"
        };

        var json = JsonSerializer.Serialize(value, DashboardJsonSerializerContext.Default.TerminalToolbarState);
        var result = JsonSerializer.Deserialize(json, DashboardJsonSerializerContext.Default.TerminalToolbarState);

        Assert.Equal(value, result);
    }

    [Theory]
    [InlineData(typeof(ConsoleLogs.ConsoleLogsPageState))]
    [InlineData(typeof(Metrics.MetricsPageState))]
    [InlineData(typeof(StructuredLogs.StructuredLogsPageState))]
    [InlineData(typeof(Traces.TracesPageState))]
    public void PageStateType_UsesGeneratedMetadata(Type pageStateType)
    {
        Assert.NotNull(DashboardJsonSerializerContext.Default.GetTypeInfo(pageStateType));
    }

    [Fact]
    public void TracesPageState_UsesGeneratedMetadata()
    {
        var value = new Traces.TracesPageState
        {
            SelectedResource = "frontend",
            SelectedSpanType = "HTTP",
            Filters =
            [
                new FieldTelemetryFilter
                {
                    Field = "trace.name",
                    Condition = FilterCondition.Contains,
                    Value = "GET"
                }
            ]
        };

        var json = JsonSerializer.Serialize(
            value,
            DashboardJsonSerializerContext.Default.TracesPageState);
        var result = JsonSerializer.Deserialize(
            json,
            DashboardJsonSerializerContext.Default.TracesPageState);

        Assert.NotNull(result);
        Assert.Equal("frontend", result.SelectedResource);
        Assert.Equal("HTTP", result.SelectedSpanType);
        var filter = Assert.Single(result.Filters);
        Assert.Equal("trace.name", filter.Field);
        Assert.Equal(FilterCondition.Contains, filter.Condition);
        Assert.Equal("GET", filter.Value);
    }
}
