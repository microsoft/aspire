// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting;

/// <summary>
/// Holds settings applicable to the AppHost run mode (when <see cref="DistributedApplicationExecutionContext.Operation"/>
/// is <see cref="DistributedApplicationOperation.Run"/>).
/// </summary>
/// <remarks>
/// <para>
/// Integrations use it to vary how their resources are launched without changing the core hosting behavior.
/// In <see cref="DistributedApplicationOperation.Publish"/> mode every property holds its default value.
/// </para>
/// </remarks>
[Experimental("ASPIREWATCH001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
[AspireDto]
public sealed class RunConfiguration
{
    /// <summary>
    /// A configuration where every aspect of the run holds its default value.
    /// </summary>
    /// <remarks>
    /// Shared rather than allocated per context because the instance is immutable.
    /// </remarks>
    internal static RunConfiguration Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether resources that support watching are watched by default in this run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Integrations that support watching launch their resources so that source changes are applied while they run,
    /// unless a resource makes its own choice. The value is a default, not a requirement: an integration that can't
    /// watch a resource starts it normally.
    /// </para>
    /// <para>
    /// The value is resolved once, when the application builder is created. The first of these applies:
    /// </para>
    /// <list type="number">
    ///   <item><description>A request from the tool that launched the AppHost to turn the default off for this run.</description></item>
    ///   <item><description>The <c>AppHost:Run:DefaultResourceWatchEnabled</c> configuration value from any configuration source, when it is <c>true</c>, <c>false</c>, or an integer (<c>0</c> is <see langword="false"/>). Any other value is ignored with a warning.</description></item>
    ///   <item><description><see cref="DistributedApplicationOptions.DefaultResourceWatchEnabled"/>.</description></item>
    ///   <item><description>The built-in default, <see langword="false"/>.</description></item>
    /// </list>
    /// </remarks>
    public bool DefaultResourceWatchEnabled { get; init; }
}
