// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model;

/// <summary>
/// Models some known property names for known types of resources.
/// </summary>
/// <remarks>
/// Used as keys in the "properties" dictionary on resource snapshots and view models.
/// Should be compared using <c>StringComparers.ResourcePropertyName</c>.
/// The comparer is source-shared, so an assembly-specific documentation link can be ambiguous.
/// </remarks>
internal static class KnownProperties
{
    public static class Resource
    {
        public const string Uid = "resource.uid";
        public const string Name = "resource.name";
        public const string Type = "resource.type";
        public const string ResourceTypeDisplayName = "resource.resourceTypeDisplayName";
        public const string DisplayName = "resource.displayName";
        public const string State = "resource.state";
        public const string StateIsInProgress = "resource.stateIsInProgress";
        public const string ExitCode = "resource.exitCode";
        public const string CreateTime = "resource.createTime";
        public const string StartTime = "resource.startTime";
        public const string StopTime = "resource.stopTime";
        public const string Source = "resource.source";
        public const string SourcePath = "resource.sourcePath";
        public const string HealthState = "resource.healthState";
        public const string ConnectionString = "resource.connectionString";
        public const string ConnectionProperties = "resource.connectionProperties";
        public const string ParentName = "resource.parentName";
        public const string LaunchConfigurationType = "resource.launchConfigurationType";
        public const string AppArgs = "resource.appArgs";
        public const string AppArgsSensitivity = "resource.appArgsSensitivity";
        public const string ExcludeFromMcp = "resource.excludeFromMcp";
        public const string WaitingFor = "resource.waitingFor";
        public const string SliceInheritedFrom = "resource.sliceInheritedFrom";
        public const string SliceExplicitStart = "resource.sliceExplicitStart";
        public const string SliceExclusion = "resource.sliceExclusion";
        public const string SliceBuild = "resource.sliceBuild";
        public const string SliceBuildSharedWith = "resource.sliceBuildSharedWith";
        public const string SliceBuildFailedIn = "resource.sliceBuildFailedIn";
        public const string UnresolvedParameters = "resource.unresolvedParameters";
        public const string TraitPrefix = "resource.trait.";
        public const string DisplayOrder = "resource.displayOrder";
    }

    public static class Container
    {
        public const string Id = "container.id";
        public const string Image = "container.image";
        public const string Ports = "container.ports";
        public const string Command = "container.command";
        public const string Args = "container.args";
        public const string Lifetime = "container.lifetime";
    }

    public static class Executable
    {
        public const string Path = "executable.path";
        public const string Pid = "executable.pid";
        public const string WorkDir = "executable.workDir";
        public const string Args = "executable.args";
    }

    public static class Project
    {
        public const string Path = "project.path";
        public const string LaunchProfile = "project.launchProfile";
        public const string LaunchCommand = "project.launchCommand";
        public const string Configuration = "project.configuration";
        public const string TargetFramework = "project.targetFramework";
        public const string TargetPath = "project.targetPath";
        public const string UseAppHost = "project.useAppHost";
    }

    public static class Terminal
    {
        public const string Enabled = "terminal.enabled";
        public const string AutoFit = "terminal.autoFit";
        public const string ReplicaIndex = "terminal.replicaIndex";
        public const string ReplicaCount = "terminal.replicaCount";
        public const string ConsumerUdsPath = "terminal.consumerUdsPath";
    }

    public static class Parameter
    {
        public const string Value = "Value";
        public const string SavedToUserSecrets = "parameter.savedToUserSecrets";
        public const string ValueSource = "parameter.valueSource";
        public const string ValueSourcePath = "parameter.valueSourcePath";
    }

    public static class Tool
    {
        public const string Package = "tool.package";
        public const string Version = "tool.version";
        public const string ExecArgs = "tool.execArgs";
    }
}

/// <summary>
/// Defines dashboard sort order values for known resource properties.
/// </summary>
internal static class KnownResourcePropertySortOrder
{
    public const int DisplayName = 0;
    public const int ResourceType = 1;
    public const int ResourceTypeDisplayName = 2;
    public const int State = 3;
    public const int HealthState = 4;
    public const int StartTime = 5;
    public const int StopTime = 6;
    public const int ExitCode = 7;
    public const int ConnectionString = 8;

    // Producers use local sort orders for their own resource-specific properties. The
    // dashboard normalizes those values after the generic dashboard-owned properties.
    // This value should always be greater than the largest known resource property.
    public static int GetProducerDefinedStart() => ConnectionString + 1;
}

// Stable wire values of KnownProperties.Parameter.ValueSource. Localize them only for display.
internal static class ParameterValueSourceIds
{
    public const string Code = "code";
    public const string CommandLine = "command-line";
    public const string ConfigurationFile = "configuration-file";
    public const string DefaultValue = "default-value";
    public const string EnvironmentVariable = "environment-variable";
    public const string Generated = "generated";
    public const string InMemoryConfiguration = "in-memory-configuration";
    public const string OtherConfigurationProvider = "other-configuration-provider";
    public const string UserInput = "user-input";
    public const string UserSecrets = "user-secrets";
}

internal static class KnownResourceTraits
{
    // Tags are not dashboard-only: they also appear in `aspire describe` output and other tooling, so the
    // name has no "Dashboard" scope. The "Aspire_" prefix keeps it apart from user traits added with WithTrait.
    public const string Tag = "Aspire_Tag";
    public const string Slice = "Aspire_Slice";
}
