// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Aspire.Hosting.ApplicationModel;
using Aspire.Shared;
using Aspire.Shared.Model.Serialization;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

/// <summary>
/// Output format for resources command (array wrapper).
/// </summary>
// `aspire describe --format json` uses this wrapper; keep docs/specs/cli-output-formats.md in sync when changing it.
internal sealed class ResourcesOutput
{
    public required ResourceJson[] Resources { get; init; }
}

[JsonSerializable(typeof(ResourcesOutput))]
[JsonSerializable(typeof(ResourceJson))]
[JsonSerializable(typeof(ResourceUrlJson))]
[JsonSerializable(typeof(ResourceVolumeJson))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(Dictionary<string, JsonNode?>))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(Dictionary<string, ResourceHealthReportJson>))]
[JsonSerializable(typeof(ResourceRelationshipJson))]
[JsonSerializable(typeof(Dictionary<string, ResourceCommandJson>))]
[JsonSerializable(typeof(ResourceCommandArgumentJson[]))]
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class ResourcesCommandJsonContext : JsonSerializerContext
{
    private static ResourcesCommandJsonContext? s_relaxedEscaping;
    private static ResourcesCommandJsonContext? s_ndjson;

    /// <summary>
    /// Gets a context with relaxed JSON escaping for non-ASCII character support (pretty-printed).
    /// </summary>
    public static ResourcesCommandJsonContext RelaxedEscaping => s_relaxedEscaping ??= new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <summary>
    /// Gets a context for NDJSON streaming (compact, one object per line).
    /// </summary>
    public static ResourcesCommandJsonContext Ndjson => s_ndjson ??= new(new JsonSerializerOptions
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

[JsonSerializable(typeof(GetSlicesResponse))]
[JsonSerializable(typeof(SliceResourceInfo))]
[JsonSerializable(typeof(SliceResourceInfo[]))]
[JsonSerializable(typeof(SliceBuildType))]
[JsonSerializable(typeof(SliceExclusionReason))]
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
internal sealed partial class SlicesCommandJsonContext : JsonSerializerContext
{
    private static SlicesCommandJsonContext? s_relaxedEscaping;

    public static SlicesCommandJsonContext RelaxedEscaping => s_relaxedEscaping ??= new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

internal sealed class DescribeCommand : BaseCommand
{
    internal override HelpGroup HelpGroup => HelpGroup.Monitoring;

    private readonly AppHostConnectionResolver _connectionResolver;
    private readonly ResourceColorMap _resourceColorMap;
    private readonly ILogger<ResourceSnapshotWatcher> _resourceSnapshotWatcherLogger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DescribeCommand> _logger;

    private static readonly Argument<string?> s_resourceArgument = new("resource")
    {
        Description = DescribeCommandStrings.ResourceArgumentDescription,
        Arity = ArgumentArity.ZeroOrOne
    };
    private static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);
    private static readonly Option<bool> s_followOption = new("--follow", "-f")
    {
        Description = DescribeCommandStrings.FollowOptionDescription
    };
    private static readonly Option<bool> s_slicesOption = new("--slices")
    {
        Description = DescribeCommandStrings.SlicesOptionDescription
    };
    private static readonly Option<ResourceOutputFormat> s_formatOption = new("--format")
    {
        Description = DescribeCommandStrings.JsonOptionDescription
    };
    private static readonly Option<bool> s_includeHiddenOption = new("--include-hidden")
    {
        Description = DescribeCommandStrings.IncludeHiddenOptionDescription
    };
    private static readonly Option<bool> s_includeDisabledCommandsOption = new("--include-disabled-commands")
    {
        Hidden = true
    };
    private static readonly Option<int?> s_appHostPidOption = new("--apphost-pid")
    {
        Hidden = true
    };

    public DescribeCommand(
        AppHostConnectionResolver connectionResolver,
        ResourceColorMap resourceColorMap,
        ILogger<ResourceSnapshotWatcher> resourceSnapshotWatcherLogger,
        IHttpClientFactory httpClientFactory,
        CommonCommandServices services)
        : base("describe", DescribeCommandStrings.Description, services)
    {
        Aliases.Add("resources");
        _resourceColorMap = resourceColorMap;
        _connectionResolver = connectionResolver;
        _resourceSnapshotWatcherLogger = resourceSnapshotWatcherLogger;
        _httpClientFactory = httpClientFactory;
        _logger = services.LoggerFactory.CreateLogger<DescribeCommand>();

        Arguments.Add(s_resourceArgument);
        Options.Add(s_appHostOption);
        Options.Add(s_followOption);
        Options.Add(s_slicesOption);
        Options.Add(s_formatOption);
        Options.Add(s_includeHiddenOption);
        Options.Add(s_includeDisabledCommandsOption);
        Options.Add(s_appHostPidOption);
        Validators.Add(result =>
        {
            var appHostPid = result.GetValue(s_appHostPidOption);
            if (appHostPid is <= 0)
            {
                result.AddError("--apphost-pid must be a positive process ID.");
            }
            else if (appHostPid is not null &&
                result.GetValue(s_appHostOption.InnerOption) is null &&
                result.GetValue(s_appHostOption.LegacyOption) is null)
            {
                result.AddError("--apphost-pid requires --apphost.");
            }

            if (result.GetValue(s_slicesOption) &&
                (result.GetValue(s_resourceArgument) is not null ||
                 result.GetValue(s_followOption) ||
                 result.GetValue(s_formatOption) == ResourceOutputFormat.Mermaid ||
                 result.GetValue(s_includeDisabledCommandsOption)))
            {
                result.AddError(DescribeCommandStrings.SlicesOptionsNotSupported);
            }
        });
    }

    protected override bool IsMachineReadableFormatRequested(ParseResult parseResult) =>
        parseResult.GetValue(s_formatOption) is ResourceOutputFormat.Json or ResourceOutputFormat.Mermaid;

    internal override bool DiscardsLogOnSuccess(ParseResult parseResult) => !parseResult.GetValue(s_followOption);

    protected override bool RunsUnderLauncherWatchdog(ParseResult parseResult) =>
        parseResult.GetValue(s_followOption);

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.StartDiagnosticActivity(Name);

        var resourceName = parseResult.GetValue(s_resourceArgument);
        var passedAppHostProjectFile = parseResult.GetValue(s_appHostOption);
        var follow = parseResult.GetValue(s_followOption);
        var slices = parseResult.GetValue(s_slicesOption);
        var format = parseResult.GetValue(s_formatOption);
        var includeHidden = parseResult.GetValue(s_includeHiddenOption);
        var includeDisabledCommands = parseResult.GetValue(s_includeDisabledCommandsOption);
        var appHostPid = parseResult.GetValue(s_appHostPidOption);

        if (follow && format == ResourceOutputFormat.Mermaid)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, DescribeCommandStrings.MermaidFollowNotSupported);
        }

        // A host that spawns `describe --follow` (the VS Code extension) can be force-killed before
        // it runs its own cleanup. BaseCommand arms the launcher watchdog before ExecuteAsync, so every
        // await below - including connection resolution and the initial snapshot load - observes a token
        // that is cancelled when that host disappears.
        await using var result = await _connectionResolver.ResolveConnectionAsync(
            passedAppHostProjectFile,
            SharedCommandStrings.ScanningForRunningAppHosts,
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.SelectAppHost, DescribeCommandStrings.SelectAppHostAction),
            SharedCommandStrings.AppHostNotRunning,
            cancellationToken,
            appHostPid: appHostPid);

        if (!result.Success)
        {
            return CommandResult.FromExitCode(AppHostConnectionResultHandler.DisplayFailureAsInformation(result, InteractionService));
        }

        var connection = result.Connection!;

        if (slices)
        {
            // Read only the finalized startup plan, without subscribing to resource snapshots.
            return await ExecuteSlicesAsync(connection, format, includeHidden, cancellationToken).ConfigureAwait(false);
        }

        // Get dashboard info while the watcher loads initial snapshots. One read serves both the dashboard links
        // and the telemetry status lookup, so the lookup costs no extra backchannel round trip.
        // When a specific resource is requested, always include hidden resources
        // so the user can describe any resource by name.
        var effectiveIncludeHidden = includeHidden || resourceName is not null;
        var dashboardInfoTask = DashboardInfoLookup.GetAsync(connection, DashboardInfoLookup.Timeout, _logger, cancellationToken);
        using var resourceWatcher = new ResourceSnapshotWatcher(
            connection,
            _resourceSnapshotWatcherLogger,
            effectiveIncludeHidden,
            bufferUpdates: follow);
        await resourceWatcher.WaitForInitialLoadAsync(cancellationToken).ConfigureAwait(false);

        // DashboardUrls lists the main dashboard URL first, followed by the Codespaces URL when there is one.
        var dashboardInfo = await dashboardInfoTask.ConfigureAwait(false);
        var dashboardBaseUrl = TelemetryCommandHelpers.ExtractDashboardBaseUrl(dashboardInfo?.DashboardUrls?.FirstOrDefault());

        // Pre-resolve colors for all resource names so that assignment is
        // deterministic regardless of which resources are displayed.
        var allSnapshots = resourceWatcher.GetAllResources();
        _resourceColorMap.ResolveAll(allSnapshots.Select(s => ResourceSnapshotMapper.GetResourceName(s, allSnapshots)));

        if (!follow)
        {
            // Derive the displayed rows from the same capture as allSnapshots. Reading the watcher again could include
            // a replica that appeared in between, and that replica would then be missing from the per-service workload
            // count used to attribute telemetry.
            var displayedSnapshots = effectiveIncludeHidden
                ? allSnapshots.ToList()
                : allSnapshots.Where(snapshot => !ResourceSnapshotMapper.IsHiddenResource(snapshot)).ToList();
            return CommandResult.FromExitCode(await ExecuteSnapshotAsync(dashboardInfo, displayedSnapshots, allSnapshots, dashboardBaseUrl, resourceName, format, includeDisabledCommands, cancellationToken));
        }

        try
        {
            return CommandResult.FromExitCode(await ExecuteWatchAsync(resourceWatcher, dashboardBaseUrl, resourceName, format, includeDisabledCommands, cancellationToken));
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
        {
            return CommandResult.Success();
        }
        catch (Exception ex) when (BackchannelDisconnectHelpers.IsExpectedDisconnect(ex))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return CommandResult.Success();
            }

            // Stopping or restarting the AppHost can tear down the JSON-RPC stream while
            // describe --follow is active. Treat the lost watch as a normal end of stream
            // rather than surfacing it as an unexpected CLI failure. Emit the status
            // message on stderr so JSON output on stdout remains parseable.
            AppHostFollowDisconnectHelpers.WriteStatusMessage(InteractionService, connection);

            return CommandResult.Success();
        }
    }

    private async Task<CommandResult> ExecuteSlicesAsync(
        IAppHostAuxiliaryBackchannel connection,
        ResourceOutputFormat format,
        bool includeHidden,
        CancellationToken cancellationToken)
    {
        if (!connection.SupportsSlicesV1)
        {
            return CommandResult.Failure(CliExitCodes.AppHostIncompatible, DescribeCommandStrings.SlicesNotSupported);
        }

        var response = await connection.GetSlicesAsync(cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return CommandResult.Failure(CliExitCodes.AppHostIncompatible, DescribeCommandStrings.SlicesNotSupported);
        }

        var normalizedResponse = NormalizeSlicesResponse(response, includeHidden);
        if (format == ResourceOutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(normalizedResponse, SlicesCommandJsonContext.RelaxedEscaping.GetSlicesResponse);
            InteractionService.DisplayRawText(json, ConsoleOutput.Standard);
        }
        else
        {
            DisplaySlicesTable(normalizedResponse);
        }

        return CommandResult.Success();
    }

    private void DisplaySlicesTable(GetSlicesResponse response)
    {
        var selectedSlices = response.SelectedSlices is { Length: > 0 } selected
            ? string.Join(", ", selected.Select(slice => slice.EscapeMarkup()))
            : "-";
        var groups = response.Slices.Length == 0
            ? "-"
            : string.Join(", ", response.Slices.Select(group => group.EscapeMarkup()));

        var selectedLabel = response.SelectedSlices is { Length: 1 }
            ? DescribeCommandStrings.SelectedSliceLabelOne
            : DescribeCommandStrings.SelectedSliceLabel;
        InteractionService.DisplayMarkupLine($"[bold]{selectedLabel.EscapeMarkup()}[/] {selectedSlices}");
        InteractionService.DisplayMarkupLine($"[bold]{DescribeCommandStrings.SlicesLabel.EscapeMarkup()}[/] {groups}");

        var table = new Table();
        table.AddBoldColumn(DescribeCommandStrings.HeaderSliceResource);
        table.AddBoldColumn(DescribeCommandStrings.HeaderSlices);
        table.AddBoldColumn(DescribeCommandStrings.HeaderInheritedFrom);
        table.AddBoldColumn(DescribeCommandStrings.HeaderStartup);
        table.AddBoldColumn(DescribeCommandStrings.HeaderBuild);

        foreach (var resource in response.Resources)
        {
            var resourceGroups = resource.Slices.Length == 0
                ? "-"
                : string.Join(", ", resource.Slices.Select(group => group.EscapeMarkup()));
            var inheritedFrom = resource.InheritedFrom?.EscapeMarkup() ?? "-";

            table.AddRow(
                resource.Name.EscapeMarkup(),
                resourceGroups,
                inheritedFrom,
                GetStartupDescription(resource),
                GetBuildDescription(resource).EscapeMarkup());
        }

        InteractionService.DisplayRenderable(table);
    }

    private static string GetStartupDescription(SliceResourceInfo resource)
    {
        var reasons = new List<string>(3);
        if (resource.ExplicitStart)
        {
            reasons.Add(DescribeCommandStrings.StartupExplicitStart);
        }
        if (resource.ExclusionReason == SliceExclusionReason.NotInSelectedSlice)
        {
            reasons.Add(DescribeCommandStrings.StartupExcludedBySelectedSlice);
        }
        if (resource.ExclusionReason == SliceExclusionReason.ExemptFromSelection)
        {
            reasons.Add(DescribeCommandStrings.StartupExemptFromSelection);
        }

        return reasons.Count == 0
            ? DescribeCommandStrings.StartupAutomatic
            : string.Join("; ", reasons);
    }

    private static string GetBuildDescription(SliceResourceInfo resource) => resource.BuildType switch
    {
        SliceBuildType.NotCoordinated => "-",
        SliceBuildType.AtStartup => DescribeCommandStrings.BuildAtStartup,
        SliceBuildType.AtStartupPersistent => DescribeCommandStrings.BuildAtStartupPersistent,
        SliceBuildType.AtStartupShared when resource.BuildSharedWith is { Length: > 0 } sharedWith =>
            string.Format(CultureInfo.CurrentCulture, DescribeCommandStrings.BuildAtStartupShared, sharedWith),
        SliceBuildType.AtStartupShared => DescribeCommandStrings.BuildAtStartupSharedUnknown,
        SliceBuildType.OnFirstStart => DescribeCommandStrings.BuildOnFirstStart,
        _ => resource.BuildType.ToString()
    };

    private static GetSlicesResponse NormalizeSlicesResponse(GetSlicesResponse response, bool includeHidden)
    {
        return new GetSlicesResponse
        {
            // Keep the selection order: it is the order the user passed to --slice.
            SelectedSlices = response.SelectedSlices ?? [],
            Slices = OrderNames(response.Slices).ToArray(),
            SliceMetadata = response.SliceMetadata is { Length: > 0 } metadata ? metadata : null,
            // Match ordinary describe: hidden helpers, such as project rebuilders, appear only with --include-hidden.
            Resources = response.Resources
                .Where(resource => includeHidden || !resource.Hidden)
                .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(resource => resource.Name, StringComparer.Ordinal)
                .Select(resource => new SliceResourceInfo
                {
                    Name = resource.Name,
                    Slices = OrderNames(resource.Slices).ToArray(),
                    InheritedFrom = resource.InheritedFrom,
                    ExplicitStart = resource.ExplicitStart,
                    ExclusionReason = resource.ExclusionReason,
                    BuildType = resource.BuildType,
                    BuildSharedWith = resource.BuildSharedWith,
                    Hidden = resource.Hidden
                })
                .ToArray()
        };
    }

    private static IOrderedEnumerable<string> OrderNames(IEnumerable<string> names) =>
        names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal);

    private async Task<int> ExecuteSnapshotAsync(GetDashboardInfoResponse? dashboardInfo, IReadOnlyList<ResourceSnapshot> snapshots, IReadOnlyList<ResourceSnapshot> appHostSnapshots, string? dashboardBaseUrl, string? resourceName, ResourceOutputFormat format, bool includeDisabledCommands, CancellationToken cancellationToken)
    {
        var allSnapshots = snapshots;

        // Filter by resource name if specified
        if (resourceName is not null)
        {
            snapshots = ResourceSnapshotMapper.ResolveResources(resourceName, snapshots).ToList();
        }

        // Check if resource was not found
        if (resourceName is not null && snapshots.Count == 0)
        {
            InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, DescribeCommandStrings.ResourceNotFound, resourceName));
            return CliExitCodes.FailedToFindProject;
        }

        if (format == ResourceOutputFormat.Mermaid)
        {
            var graphResources = snapshots.Where(r => r.ResourceType != KnownResourceTypes.Parameter).ToList();
            var resourcesByDisplayName = graphResources.ToLookup(r => r.DisplayName, StringComparers.ResourceName);
            var diagram = MermaidGraphExporter.Export(
                graphResources,
                r => r.Name,
                r => ResourceSnapshotMapper.GetResourceName(r, allSnapshots),
                r => r.Relationships
                    .Where(relationship => !string.Equals(relationship.ResourceName, r.DisplayName, StringComparisons.ResourceName))
                    .SelectMany(relationship => resourcesByDisplayName[relationship.ResourceName])
                    .Select(target => target.Name));
            InteractionService.DisplayRawText(diagram, ConsoleOutput.Standard);
        }
        else if (format == ResourceOutputFormat.Json)
        {
            // The telemetry status is a point-in-time read, so it is reported for snapshots only, not --follow.
            var telemetryStatus = await ResourceTelemetryStatus.TryGetAsync(
                dashboardInfo,
                snapshots,
                appHostSnapshots,
                _httpClientFactory,
                _logger,
                cancellationToken).ConfigureAwait(false);
            var resourceList = ResourceSnapshotMapper.MapToResourceJsonList(snapshots, dashboardBaseUrl, includeDisabledCommands: includeDisabledCommands);
            if (telemetryStatus is not null)
            {
                // MapToResourceJsonList preserves the order of its input, so each entry pairs with its snapshot.
                foreach (var (resourceJson, snapshot) in resourceList.Zip(snapshots))
                {
                    resourceJson.TelemetryReceived = telemetryStatus.GetTelemetryReceived(snapshot);
                }
            }

            var output = new ResourcesOutput { Resources = resourceList.ToArray() };
            var json = JsonSerializer.Serialize(output, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
            // Structured output always goes to stdout.
            InteractionService.DisplayRawText(json, ConsoleOutput.Standard);
        }
        else
        {
            DisplayResourcesTable(snapshots, dashboardBaseUrl);
            await DisplayNoTelemetryReceivedHintAsync(dashboardInfo, snapshots, appHostSnapshots, cancellationToken).ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteWatchAsync(ResourceSnapshotWatcher resourceWatcher, string? dashboardBaseUrl, string? resourceName, ResourceOutputFormat format, bool includeDisabledCommands, CancellationToken cancellationToken)
    {
        // Cache the last displayed content per resource to avoid duplicate output.
        // Values are either a string (JSON mode) or a ResourceDisplayState (non-JSON mode).
        var lastDisplayedContent = new Dictionary<string, object>(StringComparers.ResourceName);

        void DisplaySnapshot(ResourceSnapshot snapshot, IReadOnlyList<ResourceSnapshot> currentSnapshots)
        {
            // Skip hidden resources when not included
            if (!resourceWatcher.IncludeHidden && ResourceSnapshotMapper.IsHiddenResource(snapshot))
            {
                return;
            }

            // Filter by resource name if specified
            if (resourceName is not null)
            {
                var resolved = ResourceSnapshotMapper.ResolveResources(resourceName, currentSnapshots);
                if (!resolved.Any(r => string.Equals(r.Name, snapshot.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }
            }

            if (format == ResourceOutputFormat.Json)
            {
                var resourceJson = ResourceSnapshotMapper.MapToResourceJson(
                    snapshot,
                    currentSnapshots,
                    dashboardBaseUrl,
                    includeDisabledCommands: includeDisabledCommands);

                // NDJSON output - compact, one object per line for streaming
                var json = JsonSerializer.Serialize(resourceJson, ResourcesCommandJsonContext.Ndjson.ResourceJson);

                // Skip if the JSON is identical to the last output for this resource
                if (lastDisplayedContent.TryGetValue(snapshot.Name, out var lastValue) && lastValue is string lastJson && lastJson == json)
                {
                    return;
                }

                lastDisplayedContent[snapshot.Name] = json;
                InteractionService.DisplayRawText(json, ConsoleOutput.Standard);
            }
            else
            {
                // Human-readable update - build display state and skip if unchanged
                var displayState = BuildResourceDisplayState(snapshot, currentSnapshots);
                if (lastDisplayedContent.TryGetValue(snapshot.Name, out var lastValue) && lastValue.Equals(displayState))
                {
                    return;
                }

                lastDisplayedContent[snapshot.Name] = displayState;
                DisplayResourceUpdate(displayState);
            }
        }

        var initialCapture = resourceWatcher.CaptureAllResources();
        var currentSnapshots = initialCapture.Resources.ToList();
        var snapshotIndexes = currentSnapshots
            .Select((snapshot, index) => (snapshot.Name, index))
            .ToDictionary(item => item.Name, item => item.index, StringComparers.ResourceName);
        foreach (var snapshot in currentSnapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DisplaySnapshot(snapshot, currentSnapshots);
        }

        await foreach (var batch in resourceWatcher.WatchResourceSnapshotBatchesAsync(initialCapture.UpdateSequence, cancellationToken).ConfigureAwait(false))
        {
            var changedSnapshots = new List<ResourceSnapshot>(batch.Snapshots.Count);
            foreach (var snapshot in batch.Snapshots)
            {
                if (snapshotIndexes.TryGetValue(snapshot.Name, out var index))
                {
                    if (batch.IsResync && ReferenceEquals(currentSnapshots[index], snapshot))
                    {
                        continue;
                    }

                    currentSnapshots[index] = snapshot;
                }
                else
                {
                    snapshotIndexes.Add(snapshot.Name, currentSnapshots.Count);
                    currentSnapshots.Add(snapshot);
                }

                changedSnapshots.Add(snapshot);
            }

            foreach (var snapshot in changedSnapshots)
            {
                DisplaySnapshot(snapshot, currentSnapshots);
            }
        }

        return CliExitCodes.Success;
    }

    private void DisplayResourcesTable(IReadOnlyList<ResourceSnapshot> snapshots, string? dashboardBaseUrl)
    {
        if (snapshots.Count == 0)
        {
            InteractionService.DisplayMessage(KnownEmojis.Information, "No resources found.");
            return;
        }

        // Get display names for all resources
        var orderedItems = snapshots.Select(s => (Snapshot: s, DisplayName: ResourceSnapshotMapper.GetResourceName(s, snapshots),
                Blockers: ResourceSnapshotMapper.GetSliceBlockers(s).ToArray()))
            .OrderBy(x => x.DisplayName)
            .ToList();
        var showBlockers = orderedItems.Any(item => item.Blockers.Length > 0);

        var rowLinkDashboardUrl = TelemetryCommandHelpers.GetRowLinkDashboardUrl(HostEnvironment, dashboardBaseUrl);

        var table = HostEnvironment.CreateTable();
        table.AddBoldColumn(DescribeCommandStrings.HeaderName);
        table.AddBoldColumn(DescribeCommandStrings.HeaderType);
        table.AddBoldColumn(DescribeCommandStrings.HeaderState);
        table.AddBoldColumn(DescribeCommandStrings.HeaderHealth);
        table.AddBoldColumn(DescribeCommandStrings.HeaderURLs);
        if (showBlockers)
        {
            table.AddBoldColumn(DescribeCommandStrings.HeaderBlockedBy);
        }

        foreach (var (snapshot, displayName, blockers) in orderedItems)
        {
            var endpoints = snapshot.Urls.Length > 0
                ? string.Join(", ", OrderUrls(snapshot.Urls.Where(e => !e.IsInternal))
                    .Select(e => FormatEndpointUrl(InteractionService, e.Url, e.DisplayProperties?.DisplayName)))
                : "-";

            var type = snapshot.ResourceTypeDisplayName?.EscapeMarkup() ?? "-";
            var stateText = GetSnapshotStateMarkup(snapshot);
            var healthText = ColorHealth(snapshot.HealthStatus?.EscapeMarkup() ?? "-");

            string nameMarkup;
            if (!string.IsNullOrEmpty(rowLinkDashboardUrl))
            {
                var resourceUrl = DashboardUrls.CombineUrl(rowLinkDashboardUrl, DashboardUrls.ResourcesUrl(resource: snapshot.Name));
                nameMarkup = MarkupHelpers.SafeLink(InteractionService, resourceUrl, displayName);
            }
            else
            {
                nameMarkup = displayName.EscapeMarkup();
            }

            string[] columns = [ColorResourceName(displayName, nameMarkup), type, stateText, healthText, endpoints];
            if (showBlockers)
            {
                var details = blockers.Length == 0 ? "-" : string.Join('\n', blockers.Select(blocker => $"{blocker.Reason}: {blocker.Path}"));
                columns = [.. columns, details.EscapeMarkup()];
            }

            table.AddRow(columns);
        }

        InteractionService.DisplayRenderable(table);
    }

    private async Task DisplayNoTelemetryReceivedHintAsync(
        GetDashboardInfoResponse? dashboardInfo,
        IReadOnlyList<ResourceSnapshot> snapshots,
        IReadOnlyList<ResourceSnapshot> appHostSnapshots,
        CancellationToken cancellationToken)
    {
        // Only running resources are flagged: a resource that hasn't started yet or has stopped is not
        // expected to be exporting telemetry right now.
        var runningSnapshots = snapshots
            .Where(s => string.Equals(s.State, KnownResourceStates.Running, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var telemetryStatus = await ResourceTelemetryStatus.TryGetAsync(
            dashboardInfo,
            runningSnapshots,
            appHostSnapshots,
            _httpClientFactory,
            _logger,
            cancellationToken).ConfigureAwait(false);
        if (telemetryStatus is null)
        {
            return;
        }

        var resourceNames = runningSnapshots
            .Where(s => telemetryStatus.GetTelemetryReceived(s) == false)
            .Select(s => ResourceSnapshotMapper.GetResourceName(s, snapshots))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (resourceNames.Count == 0)
        {
            return;
        }

        InteractionService.DisplayMessage(
            KnownEmojis.Information,
            string.Format(CultureInfo.CurrentCulture, DescribeCommandStrings.NoTelemetryReceived, string.Join(", ", resourceNames)));
        InteractionService.DisplaySubtleMessage(DescribeCommandStrings.NoTelemetryReceivedHint);
    }

    private static ResourceDisplayState BuildResourceDisplayState(ResourceSnapshot snapshot, IReadOnlyList<ResourceSnapshot> allResources)
    {
        var displayName = ResourceSnapshotMapper.GetResourceName(snapshot, allResources);

        var endpoints = OrderUrls(snapshot.Urls.Where(e => !e.IsInternal))
            .Select(e => (e.Url, DisplayName: e.DisplayProperties?.DisplayName ?? ""))
            .ToArray();

        return new ResourceDisplayState(displayName, snapshot.State, snapshot.HealthStatus, endpoints);
    }

    private void DisplayResourceUpdate(ResourceDisplayState state)
    {
        var stateText = ColorState(state.State);
        var healthText = !string.IsNullOrEmpty(state.HealthStatus) ? $" ({ColorHealth(state.HealthStatus.EscapeMarkup())})" : "";
        var endpointsStr = state.Endpoints.Length > 0
            ? $" - {string.Join(", ", state.Endpoints.Select(e => FormatEndpointUrl(InteractionService, e.Url, e.DisplayName)))}"
            : "";

        InteractionService.DisplayMarkupLine($"{ColorResourceName(state.DisplayName, $"[[{state.DisplayName.EscapeMarkup()}]]")} {stateText}{healthText}{endpointsStr}");
    }

    private string ColorResourceName(string name, string displayMarkup) =>
        $"[{_resourceColorMap.GetColor(name)}]{displayMarkup}[/]";

    internal static string GetSnapshotStateMarkup(ResourceSnapshot snapshot)
    {
        // A deferred .NET build failed before the resource could start. Name the resource that has the compiler output.
        if (snapshot.State?.ToUpperInvariant() is "FAILEDTOSTART" &&
            snapshot.Properties.GetValueOrDefault(KnownProperties.Resource.SliceBuildFailedIn) is JsonValue buildFailedIn &&
            buildFailedIn.TryGetValue<string>(out var buildResource) &&
            !string.IsNullOrEmpty(buildResource))
        {
            var text = string.Format(CultureInfo.CurrentCulture, DescribeCommandStrings.StateBuildFailed, snapshot.State, buildResource).EscapeMarkup();
            return $"[red]{text}[/]";
        }

        return GetStateMarkup(snapshot.State, snapshot.ExitCode);
    }

    internal static string GetStateMarkup(string? state, int? exitCode)
    {
        if (exitCode is int code && state?.ToUpperInvariant() is "FINISHED" or "EXITED")
        {
            var text = string.Format(CultureInfo.CurrentCulture, DescribeCommandStrings.StateWithExitCode, state, code).EscapeMarkup();
            return code is 0 ? $"[grey]{text}[/]" : $"[red]{text}[/]";
        }

        return ColorState(state);
    }

    private static string ColorState(string? state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return "Unknown";
        }

        var escaped = state.EscapeMarkup();
        return state.ToUpperInvariant() switch
        {
            "RUNNING" => $"[green]{escaped}[/]",
            "FINISHED" or "EXITED" => $"[grey]{escaped}[/]",
            "FAILEDTOSTART" or "FAILED" => $"[red]{escaped}[/]",
            "STARTING" or "WAITING" => $"[yellow]{escaped}[/]",
            _ => escaped
        };
    }

    internal static IOrderedEnumerable<ResourceSnapshotUrl> OrderUrls(IEnumerable<ResourceSnapshotUrl> urls) =>
        urls.OrderByDescending(e => e.DisplayProperties?.SortOrder ?? 0)
            .ThenByDescending(e => e.Url.StartsWith("https", StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

    internal static string FormatEndpointUrl(IInteractionService interactionService, string url, string? displayName)
    {
        var text = !string.IsNullOrEmpty(displayName) ? displayName : url;
        return KnownUnsupportedUrlSchemes.IsLinkableUrl(url)
            ? MarkupHelpers.SafeLink(interactionService, url, text)
            : text.EscapeMarkup();
    }

    private static string ColorHealth(string health) => health.ToUpperInvariant() switch
    {
        "HEALTHY" => $"[green]{health}[/]",
        "UNHEALTHY" => $"[red]{health}[/]",
        "DEGRADED" => $"[yellow]{health}[/]",
        _ => health
    };

    private enum ResourceOutputFormat
    {
        Table,
        Json,
        Mermaid
    }

    /// <summary>
    /// Represents the display state of a resource for deduplication during watch mode.
    /// </summary>
    private sealed class ResourceDisplayState(string displayName, string? state, string? healthStatus, (string Url, string DisplayName)[] endpoints) : IEquatable<ResourceDisplayState>
    {
        public string DisplayName { get; } = displayName;
        public string? State { get; } = state;
        public string? HealthStatus { get; } = healthStatus;
        public (string Url, string DisplayName)[] Endpoints { get; } = endpoints;

        public bool Equals(ResourceDisplayState? other) =>
            other is not null &&
            DisplayName == other.DisplayName &&
            State == other.State &&
            HealthStatus == other.HealthStatus &&
            Endpoints.AsSpan().SequenceEqual(other.Endpoints);

        public override bool Equals(object? obj) => Equals(obj as ResourceDisplayState);

        public override int GetHashCode() =>
            HashCode.Combine(DisplayName, State, HealthStatus, Endpoints.Length);
    }
}
