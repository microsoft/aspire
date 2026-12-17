// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Dialogs;

/// <summary>
/// Shows the resources that a trace involved and the calls it made between them, as a graph.
/// </summary>
public partial class TraceGraphDialog : ComponentBase, IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();

    private IJSObjectReference? _jsModule;
    private DotNetObjectReference<TraceGraphDialogInterop>? _interopReference;
    private TraceGraph? _graph;
    private ResourceGraphFlow _flow = ResourceGraphFlow.Empty;
    private bool _isLoaded;
    private bool _isGraphInitialized;
    private bool _isDisposing;

    [Parameter, EditorRequired]
    public required OtlpTrace Content { get; set; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Dialogs> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Resources> ResourcesLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Columns> ColumnsLoc { get; init; }

    [Inject]
    public required ILogger<TraceGraphDialog> Logger { get; init; }

    private ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    public static async Task OpenDialogAsync(DashboardDialogService dialogService, string title, OtlpTrace trace)
    {
        var parameters = new DialogParameters
        {
            Title = title,
            Width = "min(1100px, 90vw)",
            Modal = true
        };

        await dialogService.ShowDialogAsync<TraceGraphDialog>(trace, parameters);
    }

    protected override async Task OnInitializedAsync()
    {
        // Without an app host, every resource is a source of telemetry and there is no resource service to ask.
        var dashboardResources = DashboardClient.IsEnabled ? DataSource.ResourceRepository.GetResources() : [];
        var telemetryResources = TelemetryRepository.GetResources(includeUninstrumentedPeers: true);

        _graph = TraceGraphMapper.Create(TraceGraphMapper.GetInvolvedResources(Content), telemetryResources, dashboardResources, ColumnsLoc, IconResolver);

        try
        {
            _flow = await ResourceGraphFlowMapper.LoadTraceAsync(TelemetryRepository, Content, _graph.Nodes, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            // The dialog was closed before the calls were read.
        }

        _isLoaded = true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The dialog renders once while the calls are being read, so the first render doesn't have what the graph needs.
        // The graph is sent its resources and calls on the first render after they are read.
        if (!_isLoaded || _isGraphInitialized || _graph is null || _isDisposing)
        {
            return;
        }

        _isGraphInitialized = true;

        try
        {
            _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-resourcegraph.js"]}");
            _interopReference = DotNetObjectReference.Create(new TraceGraphDialogInterop());

            // The graph is laid out in layers that follow the calls, so that a trace reads from the resource that started
            // it to the ones it reached. It has no menus, tags or game: those are for working with the app host's
            // resources, not for looking at one trace.
            await _jsModule.InvokeVoidAsync("initializeResourcesGraph", _interopReference, null, false, "hierarchical");
            await _jsModule.InvokeVoidAsync("updateResourcesGraph", _graph.Resources);
            await _jsModule.InvokeVoidAsync("updateResourcesGraphFlow", ResourceGraphFlowMapper.ToTraceDto(_flow, ResourcesLoc));
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Trace graph rendering stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Trace graph rendering stopped because the dialog was disposed.");
        }
    }

    private string GetEmptyMessage() => Loc[nameof(Resources.Dialogs.TraceGraphDialogNoCalls)];

    private bool HasSeverity(FlowSeverity severity) => _flow.Edges.Any(edge => edge.Severity == severity);

    public async ValueTask DisposeAsync()
    {
        _isDisposing = true;
        _cts.Cancel();

        try
        {
            if (_jsModule is not null)
            {
                // The graph script is shared by every graph on the page, so the graph of this dialog is released
                // explicitly. Otherwise its simulation would keep running after the dialog is gone.
                await _jsModule.InvokeVoidAsync("disposeResourcesGraph");
                await _jsModule.DisposeAsync().AsTask().ConfigureAwait(false);
            }
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Trace graph disposal stopped because the circuit disconnected.");
        }

        _interopReference?.Dispose();
        _cts.Dispose();
    }

    // The graph calls these by name when a resource or the calls on it are chosen. A trace graph only looks at a trace so
    // there is nothing to do for them, but the graph still reports the choice and needs an instance to report it to.
#pragma warning disable CA1822, IDE0060
    internal sealed class TraceGraphDialogInterop
    {
        [JSInvokable]
        public Task SelectResource(string id) => Task.CompletedTask;

        [JSInvokable]
        public Task SelectFlowEdge(string source, string target) => Task.CompletedTask;

        // The graph opens a menu only when this says that one is shown.
        [JSInvokable]
        public Task<bool> ResourceContextMenu(string id, int clientX, int clientY, string? _) => Task.FromResult(false);
    }
#pragma warning restore CA1822, IDE0060
}
