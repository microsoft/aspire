// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

/// <summary>
/// Names and values that the AppHost, language integrations, and the Aspire CLI share for resource watching.
/// </summary>
internal static class ResourceWatch
{
    /// <summary>
    /// The configuration key of the run-wide default for resource watching, read into
    /// <c>RunConfiguration.DefaultResourceWatchEnabled</c>.
    /// </summary>
    internal const string DefaultEnabledConfigurationKey = "AppHost:Run:DefaultResourceWatchEnabled";

    /// <summary>
    /// A private variable that turns the resource-watch default off for one run when it's <c>true</c>.
    /// </summary>
    /// <remarks>
    /// The value only ever turns the default off. A launcher passes it as a variable rather than as
    /// <see cref="DefaultEnabledConfigurationKey"/>, because arguments passed to the AppHost are added to configuration
    /// after environment variables and would otherwise be able to turn the default back on for the run.
    /// </remarks>
    internal const string DisableDefaultVariable = "ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT";

    /// <summary>
    /// A private variable that says resource watching is unavailable or limited for a run. Its value is
    /// <see cref="NoBuild"/>, <see cref="Discovery"/>, or <see cref="Native"/>.
    /// </summary>
    internal const string SuppressionVariable = "ASPIRE_RESOURCE_WATCH_SUPPRESS";

    /// <summary>The run uses existing build outputs, so resources aren't watched unless they require it.</summary>
    internal const string NoBuild = "no-build";

    /// <summary>The AppHost runs only to discover its model, so nothing is watched.</summary>
    internal const string Discovery = "discovery";

    /// <summary>The AppHost runs on a native AppHost server, which doesn't support resource watching.</summary>
    internal const string Native = "native";

    /// <summary>The backchannel capability of an AppHost that streams resource-watch coverage.</summary>
    internal const string StatusCapability = "resource-watch-status.v1";

    /// <summary>The backchannel capability of an AppHost that can reload every watched resource.</summary>
    internal const string ReloadCapability = "resource-watch-reload.v1";

    /// <summary>The resource property that holds a watched resource's coverage state.</summary>
    internal const string StateProperty = "resource.watch.state";

    /// <summary>The resource property that explains a coverage state that needs attention.</summary>
    internal const string ReasonProperty = "resource.watch.reason";

    /// <summary>The resource property that names the resource whose logs hold the watcher's output.</summary>
    internal const string LogResourceProperty = "resource.watch.log-resource";

    /// <summary>The coverage state of a resource whose watcher hasn't finished its first build.</summary>
    internal const string Pending = "pending";

    /// <summary>The coverage state of a resource whose watcher is running and applying changes.</summary>
    internal const string Watching = "watching";

    /// <summary>The coverage state of a resource whose watcher's latest build failed.</summary>
    internal const string BuildFailed = "build-failed";

    /// <summary>The coverage state of a resource that runs unwatched.</summary>
    internal const string Excluded = "excluded";

    /// <summary>The coverage state of a resource whose watch infrastructure failed.</summary>
    internal const string Failed = "failed";

    /// <summary>
    /// The logger category of resource-watch notices: messages written for the developer, which a launcher such as the
    /// Aspire CLI can show in the terminal, selected by this category and an event ID from <see cref="ResourceWatchNotice"/>.
    /// </summary>
    internal const string NoticeCategory = "Aspire.Hosting.ResourceWatch";

    /// <summary>
    /// The private variables of resource watching. They are meant for the AppHost only, so resources must not inherit
    /// them.
    /// </summary>
    internal static IReadOnlyList<string> PrivateEnvironmentVariables { get; } = Array.AsReadOnly(
    [
        DisableDefaultVariable,
        SuppressionVariable
    ]);

    /// <summary>
    /// Determines whether <paramref name="name"/> is one of <see cref="PrivateEnvironmentVariables"/>, using the
    /// platform's comparison rules for environment variable names.
    /// </summary>
    internal static bool IsPrivateEnvironmentVariable(string name) =>
        PrivateEnvironmentVariables.Contains(name, StringComparers.EnvironmentVariableName);

    /// <summary>Creates the event ID of a resource-watch notice.</summary>
    internal static Microsoft.Extensions.Logging.EventId GetEventId(ResourceWatchNotice notice) =>
        new((int)notice, $"ResourceWatch.{notice}");
}

/// <summary>
/// The kinds of resource-watch notices, whose values are the event IDs that notices are logged with under
/// <see cref="ResourceWatch.NoticeCategory"/>.
/// </summary>
internal enum ResourceWatchNotice
{
    /// <summary>A watcher finished its first build and watches its resources.</summary>
    Watching = 7100,

    /// <summary>A change was sent to running resources.</summary>
    HotReloadApplied = 7101,

    /// <summary>A watcher is rebuilding after a change that it can't apply to running resources.</summary>
    Rebuilding = 7102,

    /// <summary>A watcher is restarting resources.</summary>
    Restarting = 7103,

    /// <summary>A watcher's build failed.</summary>
    BuildFailed = 7104,

    /// <summary>A watcher's build succeeded after a failure.</summary>
    BuildSucceeded = 7105,

    /// <summary>A watched application exited unexpectedly.</summary>
    Crashed = 7106,

    /// <summary>A watcher relaunched an application.</summary>
    Relaunched = 7107,

    /// <summary>A project file changed, so the watcher is replaced.</summary>
    ProjectFileChanged = 7108,

    /// <summary>A resource runs unwatched.</summary>
    Excluded = 7109,

    /// <summary>Watch infrastructure failed.</summary>
    InfrastructureFailed = 7110,

    /// <summary>A watcher is being replaced by a fresh one that builds from source.</summary>
    Reloading = 7111,

    /// <summary>A watcher was replaced to end an application that was no longer requested.</summary>
    OrphanPurged = 7112,

    /// <summary>The configured resource-watch default isn't a valid value and is ignored.</summary>
    InvalidDefaultEnabled = 7190,
}
