// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Utils;

namespace Aspire.Dashboard.Model;

internal static class ResourceViewModelExtensions
{
    /// <summary>
    /// Converts the resource properties to a dictionary of string values.
    /// This is used to provide a consistent interface for code that works with both
    /// ResourceViewModel (Dashboard) and ResourceSnapshot (CLI).
    /// </summary>
    public static IReadOnlyDictionary<string, string?> GetPropertiesAsDictionary(this ResourceViewModel resource)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var (key, property) in resource.Properties)
        {
            if (property.Value.TryConvertToString(out var stringValue))
            {
                result[key] = stringValue;
            }
        }

        return result;
    }

    public static bool IsContainer(this ResourceViewModel resource)
    {
        return string.Equals(resource.ResourceType, KnownResourceTypes.Container, StringComparisons.ResourceType);
    }

    public static bool IsProject(this ResourceViewModel resource)
    {
        return string.Equals(resource.ResourceType, KnownResourceTypes.Project, StringComparisons.ResourceType);
    }

    public static bool IsTool(this ResourceViewModel resource)
    {
        return string.Equals(resource.ResourceType, KnownResourceTypes.Tool, StringComparisons.ResourceType);
    }

    public static bool IsExecutable(this ResourceViewModel resource, bool allowSubtypes)
    {
        if (string.Equals(resource.ResourceType, KnownResourceTypes.Executable, StringComparisons.ResourceType))
        {
            return true;
        }

        if (allowSubtypes)
        {
            return string.Equals(resource.ResourceType, KnownResourceTypes.Project, StringComparisons.ResourceType);
        }

        return false;
    }

    public static bool TryGetExitCode(this ResourceViewModel resource, out int exitCode)
    {
        return resource.TryGetCustomDataInt(KnownProperties.Resource.ExitCode, out exitCode);
    }

    public static bool TryGetContainerImage(this ResourceViewModel resource, [NotNullWhen(returnValue: true)] out string? containerImage)
    {
        return resource.TryGetCustomDataString(KnownProperties.Container.Image, out containerImage);
    }

    public static bool TryGetProjectPath(this ResourceViewModel resource, [NotNullWhen(returnValue: true)] out string? projectPath)
    {
        return resource.TryGetCustomDataString(KnownProperties.Project.Path, out projectPath);
    }
    
    public static bool TryGetToolPackage(this ResourceViewModel resource, [NotNullWhen(returnValue: true)] out string? projectPath)
    {
        return resource.TryGetCustomDataString(KnownProperties.Tool.Package, out projectPath);
    }

    public static bool TryGetExecutablePath(this ResourceViewModel resource, [NotNullWhen(returnValue: true)] out string? executablePath)
    {
        return resource.TryGetCustomDataString(KnownProperties.Executable.Path, out executablePath);
    }

    public static bool TryGetExecutableArguments(this ResourceViewModel resource, out ImmutableArray<string> arguments)
    {
        return resource.TryGetCustomDataStringArray(KnownProperties.Executable.Args, out arguments);
    }

    public static bool TryGetAppArgs(this ResourceViewModel resource, out ImmutableArray<string> arguments)
    {
        return resource.TryGetCustomDataStringArray(KnownProperties.Resource.AppArgs, out arguments);
    }

    public static bool TryGetAppArgsSensitivity(this ResourceViewModel resource, out ImmutableArray<bool> argParams)
    {
        return resource.TryGetCustomDataBoolArray(KnownProperties.Resource.AppArgsSensitivity, out argParams);
    }

    /// <summary>
    /// Returns <c>true</c> if the resource has an interactive terminal session available.
    /// </summary>
    public static bool HasTerminal(this ResourceViewModel resource)
    {
        return resource.Properties.ContainsKey(KnownProperties.Terminal.Enabled);
    }

    public static bool ShouldAutoFitTerminal(this ResourceViewModel resource)
    {
        return resource.TryGetCustomDataString(KnownProperties.Terminal.AutoFit, out var autoFit) &&
            string.Equals(autoFit, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Tries to get the per-replica consumer UDS path stamped onto the snapshot
    /// by the AppHost. Used by the dashboard's terminal WebSocket proxy to
    /// connect a local HMP v1 client to the terminal host. Returns <c>false</c>
    /// for resources that don't have a terminal or for snapshots from older
    /// AppHost builds that don't stamp this property.
    /// </summary>
    public static bool TryGetTerminalConsumerUdsPath(this ResourceViewModel resource, [NotNullWhen(returnValue: true)] out string? consumerUdsPath)
    {
        return resource.TryGetCustomDataString(KnownProperties.Terminal.ConsumerUdsPath, out consumerUdsPath);
    }
    
    public static bool TryGetWaitingForDependencies(this ResourceViewModel resource, out ImmutableArray<string> dependencies)
    {
        return resource.TryGetCustomDataStringArray(KnownProperties.Resource.WaitingFor, out dependencies) && dependencies.Length > 0;
    }

    internal static bool TryGetSliceBlockers(this ResourceViewModel resource, out ImmutableArray<SliceBlockerViewModel> blockers)
    {
        if (!resource.TryGetCustomDataStringArray(KnownProperties.Resource.SliceBlockedBy, out var names) ||
            !resource.TryGetCustomDataStringArray(KnownProperties.Resource.SliceBlockedByReason, out var reasons) ||
            !resource.TryGetCustomDataStringArray(KnownProperties.Resource.SliceBlockedByPath, out var paths))
        {
            blockers = default;
            return false;
        }

        var count = Math.Min(names.Length, Math.Min(reasons.Length, paths.Length));
        if (count == 0)
        {
            blockers = default;
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<SliceBlockerViewModel>(count);
        for (var i = 0; i < count; i++)
        {
            builder.Add(SliceBlockerViewModel.Create(names[i], reasons[i], paths[i]));
        }

        blockers = builder.MoveToImmutable();
        return true;
    }

    public static bool TryGetUnresolvedParameters(this ResourceViewModel resource, out ImmutableArray<string> parameters)
    {
        return resource.TryGetCustomDataStringArray(KnownProperties.Resource.UnresolvedParameters, out parameters) && parameters.Length > 0;
    }

    internal sealed record SliceBlockerViewModel(
        string Name,
        string Reason,
        string Path,
        string DisplayPath,
        string? Via)
    {
        private static readonly Regex s_pathEdge = new(@"\s+--(?<relationship>[^>]+)-->\s+", RegexOptions.CultureInvariant);
        private static readonly Regex s_pathSeparator = new(@"\s+--[^>]+-->\s+", RegexOptions.CultureInvariant);

        internal const string NotInSliceReason = "not-in-slice";
        internal const string ExplicitStartReason = "explicit-start";

        internal static SliceBlockerViewModel Create(string name, string reason, string path)
        {
            // Hosting emits paths in this shape:
            //   web --reference--> api --wait-for-completion--> setup
            // Keep each relationship on the displayed edge so users can distinguish why every hop blocks startup.
            var relationships = s_pathEdge.Matches(path)
                .Select(match => match.Groups["relationship"].Value.Trim())
                .ToArray();
            var resources = s_pathSeparator
                .Split(path)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value.Trim())
                .ToArray();
            var via = resources.Length > 2 ? resources[^2] : null;
            var displayPath = resources.Length > 0 ? resources[0] : path;
            for (var i = 0; i < relationships.Length && i + 1 < resources.Length; i++)
            {
                displayPath += $" \u2014 {relationships[i]} \u2192 {resources[i + 1]}";
            }

            return new SliceBlockerViewModel(name, reason, path, displayPath, via);
        }
    }

    public static bool TryGetResolvedWaitingForDependencies(
        this ResourceViewModel resource,
        IEnumerable<ResourceViewModel> allResources,
        out ImmutableArray<string> dependencies)
    {
        if (!resource.TryGetWaitingForDependencies(out var waitingForDependencies))
        {
            dependencies = default;
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<string>(waitingForDependencies.Length);
        var seenDependencies = new HashSet<string>(StringComparers.ResourceName);

        foreach (var dependency in waitingForDependencies)
        {
            var resolvedDependency = dependency;
            var matchingResource = FindResourceByName(dependency, allResources);
            if (matchingResource is null)
            {
                matchingResource = FindSingleResourceByDisplayName(dependency, allResources);
            }

            if (matchingResource is not null)
            {
                resolvedDependency = ResourceViewModel.GetResourceName(matchingResource, allResources);
            }

            if (seenDependencies.Add(resolvedDependency))
            {
                builder.Add(resolvedDependency);
            }
        }

        dependencies = builder.ToImmutable();
        return dependencies.Length > 0;
    }

    private static ResourceViewModel? FindResourceByName(string name, IEnumerable<ResourceViewModel> allResources)
    {
        foreach (var resource in allResources)
        {
            if (string.Equals(resource.Name, name, StringComparisons.ResourceName))
            {
                return resource;
            }
        }

        return null;
    }

    private static ResourceViewModel? FindSingleResourceByDisplayName(string displayName, IEnumerable<ResourceViewModel> allResources)
    {
        ResourceViewModel? matchingResource = null;
        var matchCount = 0;

        foreach (var resource in allResources)
        {
            if (!string.Equals(resource.DisplayName, displayName, StringComparisons.ResourceName))
            {
                continue;
            }

            matchCount++;
            if (matchCount > 1)
            {
                return null;
            }

            matchingResource = resource;
        }

        return matchCount == 1 ? matchingResource : null;
    }

    private static bool TryGetCustomDataString(this ResourceViewModel resource, string key, [NotNullWhen(returnValue: true)] out string? s)
    {
        if (resource.Properties.TryGetValue(key, out var property) && property.Value.TryConvertToString(out var valueString))
        {
            s = valueString;
            return true;
        }

        s = null;
        return false;
    }

    private static bool TryGetCustomDataStringArray(this ResourceViewModel resource, string key, out ImmutableArray<string> strings)
    {
        if (resource.Properties.TryGetValue(key, out var property) && property is { Value: { ListValue: not null } value })
        {
            var builder = ImmutableArray.CreateBuilder<string>(value.ListValue.Values.Count);

            foreach (var element in value.ListValue.Values)
            {
                if (!element.TryConvertToString(out var elementString))
                {
                    strings = default;
                    return false;
                }

                builder.Add(elementString);
            }

            strings = builder.MoveToImmutable();
            return true;
        }

        strings = default;
        return false;
    }

    private static bool TryGetCustomDataBoolArray(this ResourceViewModel resource, string key, out ImmutableArray<bool> bools)
    {
        if (resource.Properties.TryGetValue(key, out var property) && property is { Value: { ListValue: not null } value })
        {
            var builder = ImmutableArray.CreateBuilder<bool>(value.ListValue.Values.Count);

            foreach (var element in value.ListValue.Values)
            {
                if (!element.HasNumberValue)
                {
                    bools = default;
                    return false;
                }

                builder.Add(Convert.ToBoolean(element.NumberValue));
            }

            bools = builder.MoveToImmutable();
            return true;
        }

        bools = default;
        return false;
    }

    private static bool TryGetCustomDataInt(this ResourceViewModel resource, string key, out int i)
    {
        if (resource.Properties.TryGetValue(key, out var property) && property.Value.TryConvertToInt(out i))
        {
            return true;
        }

        i = 0;
        return false;
    }
}
