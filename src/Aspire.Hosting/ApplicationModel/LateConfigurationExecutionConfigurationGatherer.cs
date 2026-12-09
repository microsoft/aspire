// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRERESOURCELIFECYCLE001

using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Runs a resource's <see cref="LateConfigurationCallbackAnnotation"/> callbacks against the arguments and environment
/// variables gathered so far. Add it after the steps that add arguments and variables, and before preparation and
/// value resolution.
/// </summary>
internal sealed class LateConfigurationExecutionConfigurationGatherer(string resourceInstanceId) : IExecutionConfigurationGatherer
{
    public async ValueTask GatherAsync(IExecutionConfigurationGathererContext context, IResource resource, ILogger resourceLogger, DistributedApplicationExecutionContext executionContext, CancellationToken cancellationToken = default)
    {
        if (!resource.TryGetAnnotationsOfType<LateConfigurationCallbackAnnotation>(out var callbacks))
        {
            return;
        }

        var callbackContext = new LateConfigurationCallbackAnnotationContext
        {
            ExecutionContext = executionContext,
            Resource = resource,
            ResourceInstanceId = resourceInstanceId,
            Arguments = context.Arguments,
            EnvironmentVariables = context.EnvironmentVariables,
            Logger = resourceLogger,
            CancellationToken = cancellationToken,
        };

        foreach (var callback in callbacks)
        {
            await callback.Callback(callbackContext).ConfigureAwait(false);
        }
    }
}
