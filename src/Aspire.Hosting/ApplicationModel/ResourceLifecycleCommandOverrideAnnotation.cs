// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Replaces one of the built-in lifecycle commands that Aspire adds to a resource, without changing the resource's
/// other commands.
/// </summary>
/// <remarks>
/// <para>
/// Aspire adds the Start, Stop, and Restart commands, and Rebuild for .NET projects, to the executable and container
/// resources that it runs. When it creates one of these commands, it passes the command to every override whose
/// <see cref="CommandName"/> matches, in annotation order, and each override receives the previous override's result.
/// The factory can return the command it receives, return a new command that delegates to its callbacks, or return a
/// replacement with the same <see cref="ResourceCommandAnnotation.Name"/>.
/// </para>
/// <para>
/// An override doesn't add a command that Aspire wouldn't add, and it has no effect on a resource that excludes its
/// lifecycle commands. Aspire creates the lifecycle commands once, when it prepares the application's resources, so
/// add overrides before the application starts, for example when the resource is added or in a
/// <see cref="BeforeStartEvent"/> subscriber. An override added later has no effect, and Aspire logs a warning
/// for it.
/// </para>
/// <para>
/// This is an experimental feature and may change in future releases.
/// </para>
/// </remarks>
/// <param name="commandName">
/// The name of the built-in command to replace, one of the lifecycle command names on <see cref="KnownResourceCommands"/>.
/// </param>
/// <param name="factory">The factory that receives the current command and returns the command to use instead.</param>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class ResourceLifecycleCommandOverrideAnnotation(
    string commandName,
    Func<ResourceCommandAnnotation, ResourceCommandAnnotation> factory) : IResourceAnnotation
{
    /// <summary>
    /// Gets the name of the built-in lifecycle command to replace.
    /// </summary>
    public string CommandName { get; } = commandName ?? throw new ArgumentNullException(nameof(commandName));

    /// <summary>
    /// Gets the factory that receives the current command and returns the command to use instead.
    /// </summary>
    public Func<ResourceCommandAnnotation, ResourceCommandAnnotation> Factory { get; } =
        factory ?? throw new ArgumentNullException(nameof(factory));
}
