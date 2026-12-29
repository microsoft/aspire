// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents an annotation that provides a callback to set the labels (key/value pairs of metadata) of a container.
/// </summary>
/// <remarks>
/// <para>
/// Every label set on a container resource, whether with a fixed value or computed by a callback, is represented by this
/// annotation. The callbacks run in the order their annotations were added, each writing into the same
/// <see cref="ContainerLabelCallbackContext.Labels"/> dictionary, so a later callback overrides a label set by an earlier one.
/// They run when the container is created in run mode, and when the container is published by publishers that support labels.
/// </para>
/// <para>
/// To gather the unresolved labels for a resource, use
/// <see cref="ResourceExtensions.GetContainerLabelsAsync(IResource, DistributedApplicationExecutionContext, Microsoft.Extensions.Logging.ILogger, CancellationToken)"/>,
/// which runs the callbacks and then removes labels suppressed with
/// <see cref="ContainerResourceBuilderExtensions.SuppressContainerLabel{T}(IResourceBuilder{T}, string)"/>.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerToString(),nq}")]
public sealed class ContainerLabelCallbackAnnotation : IResourceAnnotation
{
    // Set only for a label with a fixed value, to show it in the debugger.
    private readonly string? _name;
    private readonly string? _value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ContainerLabelCallbackAnnotation"/> class with the specified callback.
    /// </summary>
    /// <param name="callback">The callback that sets labels on <see cref="ContainerLabelCallbackContext.Labels"/>.</param>
    public ContainerLabelCallbackAnnotation(Action<ContainerLabelCallbackContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        Callback = context =>
        {
            callback(context);
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ContainerLabelCallbackAnnotation"/> class with the specified asynchronous callback.
    /// </summary>
    /// <param name="callback">The callback that sets labels on <see cref="ContainerLabelCallbackContext.Labels"/>.</param>
    public ContainerLabelCallbackAnnotation(Func<ContainerLabelCallbackContext, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        Callback = callback;
    }

    // A label with a fixed value is a callback too, so that a single annotation type carries every label and the order
    // of WithContainerLabel and callback calls decides which value wins, as it does for environment variables.
    internal ContainerLabelCallbackAnnotation(string name, string value)
        : this(context => context.Labels[name] = value)
    {
        _name = name;
        _value = value;
    }

    /// <summary>
    /// Gets the callback that sets labels on <see cref="ContainerLabelCallbackContext.Labels"/>.
    /// </summary>
    public Func<ContainerLabelCallbackContext, Task> Callback { get; }

    private string DebuggerToString()
    {
        var text = $@"Type = {GetType().Name}";
        if (_name is not null)
        {
            text += $@", Name = ""{_name}"", Value = ""{_value}""";
        }
        return text;
    }
}
