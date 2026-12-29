// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents the context passed to a <see cref="ContainerLabelCallbackAnnotation"/> callback, which sets the labels of a container.
/// </summary>
/// <param name="executionContext">The execution context for this invocation of the AppHost.</param>
/// <param name="resource">The resource whose container labels are being set.</param>
/// <param name="labels">The labels set so far, which the callback adds to or changes. A new dictionary is created when <see langword="null"/>.</param>
/// <param name="cancellationToken">A <see cref="CancellationToken"/>.</param>
public sealed class ContainerLabelCallbackContext(DistributedApplicationExecutionContext executionContext, IResource resource, Dictionary<string, object>? labels = null, CancellationToken cancellationToken = default)
{
    /// <summary>
    /// Gets the labels of the container, keyed by label name.
    /// </summary>
    /// <remarks>
    /// Label names are compared ordinally (case-sensitively) and must not be blank.
    /// Values can be strings or expression values, just like <see cref="EnvironmentCallbackContext.EnvironmentVariables"/>.
    /// They must not be <see langword="null"/> or resolve to an empty string.
    /// </remarks>
    public Dictionary<string, object> Labels { get; } = labels ?? new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the resource whose container labels are being set.
    /// </summary>
    public IResource Resource { get; } = resource ?? throw new ArgumentNullException(nameof(resource));

    /// <summary>
    /// Gets the execution context for this invocation of the AppHost.
    /// </summary>
    /// <remarks>
    /// Use <see cref="DistributedApplicationExecutionContext.IsPublishMode"/> to set different labels when the container is published.
    /// </remarks>
    public DistributedApplicationExecutionContext ExecutionContext { get; } = executionContext ?? throw new ArgumentNullException(nameof(executionContext));

    /// <summary>
    /// Gets or sets the logger to use for logging.
    /// </summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// Gets the <see cref="System.Threading.CancellationToken"/> associated with the callback context.
    /// </summary>
    public CancellationToken CancellationToken { get; } = cancellationToken;
}
