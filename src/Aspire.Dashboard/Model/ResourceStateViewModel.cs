// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Resources;
using Humanizer;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;
using SliceBuildType = Aspire.DashboardService.Proto.V1.SliceBuildType;
using SliceExclusionReason = Aspire.DashboardService.Proto.V1.SliceExclusionReason;

namespace Aspire.Dashboard.Model;

internal class ResourceStateViewModel(string text, Icon icon, Color color)
{
    public string Text { get; } = text;
    public Icon Icon { get; } = icon;
    public Color Color { get; } = color;

    /// <summary>
    /// Gets data needed to populate the content of the state column.
    /// </summary>
    internal static ResourceStateViewModel GetStateViewModel(
        ResourceViewModel resource,
        IStringLocalizer<Columns> loc,
        bool showCustomProgress = false,
        bool showSliceBlockerReason = false)
    {
        var (icon, color) = GetStateIcon(resource, showCustomProgress);
        var text = GetStateText(resource, loc, showSliceBlockerReason);

        return new ResourceStateViewModel(text, icon, color);
    }

    private static (Icon icon, Color color) GetStateIcon(ResourceViewModel resource, bool showCustomProgress)
    {
        // Browse the icon library at: https://aka.ms/fluentui-system-icons
        Icon icon;
        Color color;

        if (resource.IsStopped())
        {
            if (resource.TryGetExitCode(out var exitCode) && exitCode is not 0)
            {
                // Process completed unexpectedly, hence the non-zero code. This is almost certainly an error, so warn users.
                icon = new Icons.Filled.Size16.ErrorCircle();
                color = Color.Error;
            }
            else if (resource.IsFinishedState() || resource.IsExitedState())
            {
                // Process completed successfully.
                icon = new Icons.Regular.Size16.RecordStop();
                color = Color.Info;
            }
            else
            {
                // Process completed, which may not have been unexpected.
                icon = new Icons.Filled.Size16.Warning();
                color = Color.Warning;
            }
        }
        else if (resource.KnownState is KnownResourceState.UnresolvedParameters)
        {
            icon = new Icons.Filled.Size16.Warning();
            color = Color.Warning;
        }
        else if (resource.IsUnusableTransitoryState() || resource.IsUnknownState() || resource.IsNotStarted() ||
            (showCustomProgress && resource is { KnownState: null, IsStateInProgress: true, StateStyle: not ("error" or "warning" or "success") }))
        {
            icon = new Icons.Filled.Size16.CircleHint(); // A dashed, hollow circle.
            color = Color.Info;
        }
        else if (resource.IsRuntimeUnhealthy())
        {
            icon = new Icons.Filled.Size16.Warning();
            color = Color.Warning;
        }
        else if (resource.HasNoState())
        {
            icon = new Icons.Filled.Size16.Circle();
            color = Color.Info;
        }
        else if (!string.IsNullOrEmpty(resource.StateStyle))
        {
            (icon, color) = resource.StateStyle switch
            {
                "warning" => ((Icon)new Icons.Filled.Size16.Warning(), Color.Warning),
                "error" => (new Icons.Filled.Size16.ErrorCircle(), Color.Error),
                "success" => (new Icons.Filled.Size16.CheckmarkCircle(), Color.Success),
                "info" => (new Icons.Filled.Size16.Info(), Color.Info),
                _ => (new Icons.Filled.Size16.Circle(), Color.Default)
            };
        }
        else if (resource.HealthStatus is HealthStatus.Unhealthy or HealthStatus.Degraded)
        {
            icon = new Icons.Filled.Size16.CheckmarkCircleWarning();
            color = Color.Warning;
        }
        else
        {
            icon = new Icons.Filled.Size16.CheckmarkCircle();
            color = Color.Success;
        }

        return (icon, color);
    }

    /// <summary>
    /// Gets the tooltip for a cell in the state column of the resource grid.
    /// </summary>
    /// <remarks>
    /// This is a static method so it can be called at the level of the parent column.
    /// </remarks>
    internal static string GetResourceStateTooltip(ResourceViewModel resource, IStringLocalizer<Columns> loc, IEnumerable<ResourceViewModel>? allResources = null)
    {
        if (resource.IsFailedToStart())
        {
            return loc.GetString(nameof(Columns.StateColumnResourceFailedToStart), resource.ResourceTypeDisplayName);
        }
        else if (resource.IsStopped())
        {
            if (resource.TryGetExitCode(out var exitCode) && exitCode is not 0)
            {
                // Process completed unexpectedly, hence the non-zero code. This is almost certainly an error, so warn users.
                return loc.GetString(nameof(Columns.StateColumnResourceExitedUnexpectedly), resource.ResourceTypeDisplayName, exitCode);
            }
            else
            {
                // Process completed, which may not have been unexpected.
                return loc.GetString(nameof(Columns.StateColumnResourceExited), resource.ResourceTypeDisplayName);
            }
        }
        else if (resource is { KnownState: KnownResourceState.Running, HealthStatus: not HealthStatus.Healthy })
        {
            // Resource is running but not healthy (initializing).
            return loc[nameof(Columns.RunningAndUnhealthyResourceStateToolTip)];
        }
        else if (resource.IsRuntimeUnhealthy() && resource.IsContainer())
        {
            // DCP reports the container runtime is unhealthy. Most likely the container runtime (e.g. Docker) isn't running.
            return loc[nameof(Columns.StateColumnResourceContainerRuntimeUnhealthy)];
        }
        else if (resource.KnownState is KnownResourceState.UnresolvedParameters &&
            resource.TryGetUnresolvedParameters(out var parameters))
        {
            return loc.GetString(nameof(Columns.StateColumnResourceWaitingForParameters), string.Join(", ", parameters));
        }
        else if (resource.IsWaiting())
        {
            if (resource.TryGetSliceBlockers(out var blockers))
            {
                var blocker = blockers[0];
                return (blocker.Reason, blocker.Via) switch
                {
                    (ResourceViewModelExtensions.SliceBlockerViewModel.NotInSliceReason, { } via) =>
                        loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlockerNotInSliceVia), blocker.Name, via),
                    (ResourceViewModelExtensions.SliceBlockerViewModel.NotInSliceReason, null) =>
                        loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlockerNotInSlice), blocker.Name),
                    (ResourceViewModelExtensions.SliceBlockerViewModel.ExplicitStartReason, { } via) =>
                        loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlockerExplicitStartVia), blocker.Name, via),
                    (ResourceViewModelExtensions.SliceBlockerViewModel.ExplicitStartReason, null) =>
                        loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlockerExplicitStart), blocker.Name),
                    (_, { } via) =>
                        loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlockerVia), blocker.Name, via),
                    _ => loc.GetString(nameof(Columns.StateColumnResourceWaitingForSliceBlocker), blocker.Name)
                };
            }

            if (allResources is not null
                ? resource.TryGetResolvedWaitingForDependencies(allResources, out var dependencies)
                : resource.TryGetWaitingForDependencies(out dependencies))
            {
                return loc.GetString(nameof(Columns.StateColumnResourceWaitingFor), string.Join(", ", dependencies));
            }

            return loc[nameof(Columns.StateColumnResourceWaiting)];
        }
        else if (resource.IsNotStarted())
        {
            if (GetSliceStateDescription(resource) is { } description)
            {
                return loc.GetString(description.ResourceName, description.Group);
            }

            if (resource.Slice is { ExclusionReason: SliceExclusionReason.NotInSelectedSlice, SelectedTag: { } tag } slice)
            {
                return loc.GetString(slice.BuildType == SliceBuildType.Deferred
                    ? nameof(Columns.StateColumnResourceNotInSliceTagDeferred)
                    : nameof(Columns.StateColumnResourceNotInSliceTag), tag);
            }

            return loc[nameof(Columns.StateColumnResourceNotStarted)];
        }

        // Fallback to text displayed in column.
        return GetStateText(resource, loc, showSliceBlockerReason: false);
    }

    internal static (string ResourceName, string Group)? GetSliceStateDescription(ResourceViewModel resource)
    {
        // Slice metadata describes initial selection, not the current state after a manual Start.
        if (resource.IsNotStarted() &&
            resource.Slice is { ExclusionReason: SliceExclusionReason.NotInSelectedSlice, SelectedSlice: { } selectedSlice } slice)
        {
            var resourceName = slice.BuildType == SliceBuildType.Deferred
                ? nameof(Columns.StateColumnResourceNotInSliceDeferred)
                : nameof(Columns.StateColumnResourceNotInSlice);

            return (resourceName, selectedSlice);
        }

        return null;
    }

    private static string GetStateText(ResourceViewModel resource, IStringLocalizer<Columns> loc, bool showSliceBlockerReason)
    {
        if (showSliceBlockerReason && resource.IsWaiting() && resource.TryGetSliceBlockers(out var blockers))
        {
            var blocker = blockers[0];
            return (blocker.Reason, blocker.Via) switch
            {
                (ResourceViewModelExtensions.SliceBlockerViewModel.NotInSliceReason, { } via) =>
                    loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlockerNotInSliceVia), blocker.Name, via),
                (ResourceViewModelExtensions.SliceBlockerViewModel.NotInSliceReason, null) =>
                    loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlockerNotInSlice), blocker.Name),
                (ResourceViewModelExtensions.SliceBlockerViewModel.ExplicitStartReason, { } via) =>
                    loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlockerExplicitStartVia), blocker.Name, via),
                (ResourceViewModelExtensions.SliceBlockerViewModel.ExplicitStartReason, null) =>
                    loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlockerExplicitStart), blocker.Name),
                (_, { } via) =>
                    loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlockerVia), blocker.Name, via),
                _ => loc.GetString(nameof(Columns.StateColumnResourceWaitingSliceBlocker), blocker.Name)
            };
        }

        return resource switch
        {
            { State: null or "" } => loc[Columns.UnknownStateLabel],
            { KnownState: KnownResourceState.Running, HealthStatus: not HealthStatus.Healthy } => $"{resource.State.Humanize()} ({(resource.HealthStatus ?? HealthStatus.Unhealthy).Humanize()})",
            _ => resource.State.Humanize()
        };
    }
}
