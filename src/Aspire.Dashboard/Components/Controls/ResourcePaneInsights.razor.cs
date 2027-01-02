// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components;

public partial class ResourcePaneInsights
{
    private ResourcePaneActivitySnapshot? _snapshot;

    /// <summary>
    /// The resource list's activity, which the insights follow as it changes.
    /// </summary>
    [Parameter, EditorRequired]
    public required ResourcePaneActivityStore Activity { get; set; }

    [Parameter, EditorRequired]
    public required ResourceKey ResourceKey { get; set; }

    [Parameter, EditorRequired]
    public required string ResourceName { get; set; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    protected override void OnInitialized() => Activity.Changed += OnActivityChanged;

    protected override void OnParametersSet() => _snapshot = Activity.GetSnapshot(ResourceKey);

    private void OnActivityChanged()
    {
        var snapshot = Activity.GetSnapshot(ResourceKey);
        if (snapshot != _snapshot)
        {
            _snapshot = snapshot;
            StateHasChanged();
        }
    }

    private static string FormatCount(int count, bool sampled)
    {
        var formatted = count.ToString("N0", CultureInfo.CurrentCulture);
        return sampled ? $"{formatted}+" : formatted;
    }

    private string GetLinkLabel(string description) => $"{ResourceName}: {description}";

    private string GetTracesUrl(ResourcePaneActivitySnapshot snapshot, bool failed)
    {
        List<FieldTelemetryFilter> filters =
        [
            new() { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.GreaterThanOrEqual, Value = snapshot.WindowStart.ToString("O", CultureInfo.InvariantCulture) },
            new() { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.LessThan, Value = snapshot.WindowEnd.ToString("O", CultureInfo.InvariantCulture) }
        ];
        if (failed)
        {
            filters.Add(new() { Field = KnownTraceFields.StatusField, Condition = FilterCondition.Equals, Value = nameof(OtlpSpanStatusCode.Error) });
        }

        // The timestamp filter grammar escapes ':' before URL encoding. Preserve both
        // layers (e.g. "%253A"); the traces page decodes them in the reverse order.
        return DashboardUrls.TracesUrl(ResourceKey.GetCompositeName(), filters: TelemetryFilterFormatter.SerializeFiltersToString(filters));
    }

    public void Dispose() => Activity.Changed -= OnActivityChanged;
}
