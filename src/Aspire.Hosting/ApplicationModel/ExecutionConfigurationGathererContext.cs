// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Backchannel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApplicationModel;

internal class ExecutionConfigurationGathererContext : IExecutionConfigurationGathererContext
{
    /// <inheritdoc/>
    public List<object> Arguments { get; } = new();

    /// <inheritdoc/>
    public Dictionary<string, object> EnvironmentVariables { get; } = new();

    /// <summary>
    /// Additional configuration data collected during gathering.
    /// </summary>
    internal HashSet<IExecutionConfigurationData> AdditionalConfigurationData { get; } = new();

    /// <inheritdoc/>
    public void AddAdditionalData(IExecutionConfigurationData metadata)
    {
        AdditionalConfigurationData.Add(metadata);
    }

    /// <summary>
    /// Resolves the actual <see cref="IExecutionConfigurationResult"/> from the gatherer context.
    /// </summary>
    /// <param name="resource">The resource for which the configuration is being resolved.</param>
    /// <param name="resourceLogger">The logger associated with the resource.</param>
    /// <param name="executionContext">The execution context of the distributed application.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains the resolved resource configuration.
    /// </returns>
    internal async Task<IExecutionConfigurationResult> ResolveAsync(
        IResource resource,
        ILogger resourceLogger,
        DistributedApplicationExecutionContext executionContext,
        CancellationToken cancellationToken = default)
    {
        HashSet<object> references = new();
        var launchToolArgumentsData = AdditionalConfigurationData.OfType<UnresolvedLaunchToolArgumentsData>().FirstOrDefault();
        var argumentCapacity = Arguments.Count + (launchToolArgumentsData?.Arguments.Length ?? 0);
        List<(object Unprocessed, string Value, bool IsSensitive)> resolvedArguments = new(argumentCapacity);
        Dictionary<string, (object Unprocessed, string Value)> resolvedEnvironmentVariables = new(EnvironmentVariables.Count);
        List<Exception> exceptions = new();
        var resolvedLaunchToolArgumentCount = 0;

        // Start every read before awaiting any of them. Awaiting each value in turn hides later blockers:
        // a resource that needs two parameters without values would only report the second parameter as
        // unresolved after the first one is set. Results are still processed in declaration order below.
        var launchToolArguments = launchToolArgumentsData?.Arguments ?? [];
        var launchToolArgumentReads = new Task<(ResolvedValue? Value, Exception? Error)>[launchToolArguments.Length];
        for (var i = 0; i < launchToolArguments.Length; i++)
        {
            launchToolArgumentReads[i] = ResolveArgumentAsync(launchToolArguments[i]);
        }

        var argumentReads = new Task<(ResolvedValue? Value, Exception? Error)>[Arguments.Count];
        for (var i = 0; i < Arguments.Count; i++)
        {
            argumentReads[i] = ResolveArgumentAsync(Arguments[i]);
        }

        var environmentVariables = EnvironmentVariables.ToArray();
        var environmentVariableReads = new Task<(ResolvedValue? Value, Exception? Error)>[environmentVariables.Length];
        for (var i = 0; i < environmentVariables.Length; i++)
        {
            environmentVariableReads[i] = ResolveEnvironmentVariableAsync(environmentVariables[i]);
        }

        for (var i = 0; i < launchToolArguments.Length; i++)
        {
            var (resolvedValue, error) = await launchToolArgumentReads[i].ConfigureAwait(false);
            if (AddResolvedArgument(launchToolArguments[i], resolvedValue, error))
            {
                // Resolution drops null values. Count only launch tool values that survived so a missing
                // prefix value cannot make consumers treat the first ordinary argument as part of the prefix.
                resolvedLaunchToolArgumentCount++;
            }
        }

        for (var i = 0; i < Arguments.Count; i++)
        {
            var (resolvedValue, error) = await argumentReads[i].ConfigureAwait(false);
            AddResolvedArgument(Arguments[i], resolvedValue, error);
        }

        for (var i = 0; i < environmentVariables.Length; i++)
        {
            var kvp = environmentVariables[i];
            var (resolvedValue, error) = await environmentVariableReads[i].ConfigureAwait(false);
            if (error is not null)
            {
                exceptions.Add(error);
            }
            else if (resolvedValue?.Value is not null)
            {
                if (resolvedValue.IsSensitive)
                {
                    // Snapshots lose expression sensitivity metadata. Remember complete values so
                    // composed secrets, such as merged GOFLAGS, remain redacted by the backchannel.
                    // Standalone execution contexts may not have a backchannel redaction history.
                    executionContext.ServicesOrNull?.GetService<SecretRedactionHistory>()?.AddValues([resolvedValue.Value]);
                }

                resolvedEnvironmentVariables[kvp.Key] = (kvp.Value, resolvedValue.Value);
                if (kvp.Value is IValueProvider or IManifestExpressionProvider)
                {
                    references.Add(kvp.Value);
                }
            }
        }

        var resolvedAdditionalConfigurationData = AdditionalConfigurationData;
        if (launchToolArgumentsData is not null)
        {
            resolvedAdditionalConfigurationData = AdditionalConfigurationData
                .Where(data => data is not UnresolvedLaunchToolArgumentsData && data is not LaunchToolArgumentsData)
                .ToHashSet();

            resolvedAdditionalConfigurationData.Add(new LaunchToolArgumentsData(resolvedLaunchToolArgumentCount, launchToolArgumentsData.ShowInCommandLine));
        }

        return new ExecutionConfigurationResult
        {
            References = references,
            ArgumentsWithUnprocessed = resolvedArguments,
            EnvironmentVariablesWithUnprocessed = resolvedEnvironmentVariables,
            AdditionalConfigurationData = resolvedAdditionalConfigurationData,
            Exception = exceptions.Count == 0 ? null : new AggregateException("One or more errors occurred while resolving resource configuration.", exceptions)
        };

        bool AddResolvedArgument(object argument, ResolvedValue? resolvedValue, Exception? error)
        {
            if (error is not null)
            {
                exceptions.Add(error);
                return false;
            }

            if (resolvedValue?.Value is null)
            {
                return false;
            }

            resolvedArguments.Add((argument, resolvedValue.Value, resolvedValue.IsSensitive));
            if (argument is IValueProvider or IManifestExpressionProvider)
            {
                references.Add(argument);
            }

            return true;
        }

        // Failures are logged when they happen rather than in declaration order, so a failed dependency
        // is reported immediately even while other values are still waiting.
        async Task<(ResolvedValue? Value, Exception? Error)> ResolveArgumentAsync(object argument)
        {
            try
            {
                return (await resource.ResolveValueAsync(executionContext, resourceLogger, argument, null, cancellationToken).ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                resourceLogger.LogError(ex, "Failed to resolve argument for resource '{ResourceName}'. A dependency may have failed to start.", resource.Name);
                return (null, ex);
            }
        }

        async Task<(ResolvedValue? Value, Exception? Error)> ResolveEnvironmentVariableAsync(KeyValuePair<string, object> environmentVariable)
        {
            try
            {
                return (await resource.ResolveValueAsync(executionContext, resourceLogger, environmentVariable.Value, null, cancellationToken).ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                resourceLogger.LogError(ex, "Failed to resolve environment variable '{EnvironmentVariable}' for resource '{ResourceName}'. A dependency may have failed to start.", environmentVariable.Key, resource.Name);
                return (null, ex);
            }
        }
    }
}
