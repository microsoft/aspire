// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Http;
using Aspire.Dashboard.Utils;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ViewportSize))]
[JsonSerializable(typeof(BrowserInfo))]
[JsonSerializable(typeof(TerminalViewOptions))]
[JsonSerializable(typeof(TerminalToolbarState))]
[JsonSerializable(typeof(TerminalSizePreset[]))]
[JsonSerializable(typeof(AspireKeyboardShortcut))]
[JsonSerializable(typeof(KeyCode[]))]
[JsonSerializable(typeof(ConsoleLogsFilters))]
[JsonSerializable(typeof(ConsoleLogs.ConsoleLogConsoleSettings))]
#if ASPIRE_LEGACY_DASHBOARD
[JsonSerializable(typeof(Components.Legacy.Pages.ConsoleLogs.ConsoleLogConsoleSettings), TypeInfoPropertyName = "LegacyConsoleLogConsoleSettings")]
#endif
[JsonSerializable(typeof(ConsoleLogs.ConsoleLogsPageState))]
[JsonSerializable(typeof(Terminals.TerminalsPageState))]
[JsonSerializable(typeof(Metrics.MetricsPageState))]
[JsonSerializable(typeof(StructuredLogs.StructuredLogsPageState))]
[JsonSerializable(typeof(Traces.TracesPageState))]
[JsonSerializable(typeof(TextVisualizerDialog.TextVisualizerDialogSettings))]
[JsonSerializable(typeof(TimeFormat))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(List<RelativeOrderMove>))]
[JsonSerializable(typeof(Dictionary<string, List<RelativeOrderMove>>))]
[JsonSerializable(typeof(List<MetricPin>))]
[JsonSerializable(typeof(List<FileReferenceViewModel>))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(ValidateTokenRequest))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Orientation))]
[JsonSerializable(typeof(PlotlyTrace[]))]
[JsonSerializable(typeof(PlotlyTrace))]
[JsonSerializable(typeof(PlotlyUserLocale))]
[JsonSerializable(typeof(GraphIconsDto))]
[JsonSerializable(typeof(List<ResourceDto>))]
[JsonSerializable(typeof(DashboardRunStore.DashboardRunMetadata))]
internal sealed partial class DashboardJsonSerializerContext : JsonSerializerContext
{
    public static JsonSerializerOptions DefaultOptions { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = Default
    };

    public static DashboardJsonSerializerContext DefaultContext { get; } = new(DefaultOptions);
}
