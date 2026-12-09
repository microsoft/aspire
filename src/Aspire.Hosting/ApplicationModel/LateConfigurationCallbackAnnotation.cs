// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Configures the arguments and environment variables of a resource instance after every other configuration step
/// that adds them, when Aspire runs the resource.
/// </summary>
/// <remarks>
/// <para>
/// When Aspire creates an executable or container instance in run mode, it runs these callbacks in annotation order
/// after the resource's argument and environment callbacks, its certificate trust configuration, and its HTTPS
/// certificate configuration, and before it prepares and resolves the values. A callback therefore sees the name of
/// every environment variable that the other steps add, such as the Kestrel certificate variables, and what it adds
/// is prepared and resolved like any other value.
/// </para>
/// <para>
/// Values in <see cref="LateConfigurationCallbackAnnotationContext.Arguments"/> and
/// <see cref="LateConfigurationCallbackAnnotationContext.EnvironmentVariables"/> aren't resolved yet: they can be
/// strings or value providers such as <see cref="ReferenceExpression"/> or <see cref="EndpointReference"/>.
/// </para>
/// <para>
/// This is an experimental feature and may change in future releases.
/// </para>
/// </remarks>
/// <param name="callback">The callback that configures the arguments and environment variables.</param>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class LateConfigurationCallbackAnnotation(Func<LateConfigurationCallbackAnnotationContext, Task> callback) : IResourceAnnotation
{
    /// <summary>
    /// Gets the callback that configures the arguments and environment variables.
    /// </summary>
    public Func<LateConfigurationCallbackAnnotationContext, Task> Callback { get; } =
        callback ?? throw new ArgumentNullException(nameof(callback));
}

/// <summary>
/// Context provided to a <see cref="LateConfigurationCallbackAnnotation"/> callback.
/// </summary>
/// <remarks>
/// This is an experimental feature and may change in future releases.
/// </remarks>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class LateConfigurationCallbackAnnotationContext
{
    /// <summary>
    /// Gets the <see cref="DistributedApplicationExecutionContext"/> for this session.
    /// </summary>
    public required DistributedApplicationExecutionContext ExecutionContext { get; init; }

    /// <summary>
    /// Gets the resource to which the annotation is applied.
    /// </summary>
    public required IResource Resource { get; init; }

    /// <summary>
    /// Gets the identifier of the resource instance being configured, as reported by
    /// <see cref="ResourceEvent.ResourceId"/>.
    /// </summary>
    public required string ResourceInstanceId { get; init; }

    /// <summary>
    /// Gets the command-line arguments gathered so far. Values can be strings or value providers.
    /// </summary>
    public required List<object> Arguments { get; init; }

    /// <summary>
    /// Gets the environment variables gathered so far, keyed by name. Values can be strings or value providers.
    /// </summary>
    public required Dictionary<string, object> EnvironmentVariables { get; init; }

    /// <summary>
    /// Gets the logger for the resource.
    /// </summary>
    public required ILogger Logger { get; init; }

    /// <summary>
    /// Gets the <see cref="System.Threading.CancellationToken"/> that can be used to cancel the operation.
    /// </summary>
    public required CancellationToken CancellationToken { get; init; }
}
