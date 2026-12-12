// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Hashing;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.Provisioning.Internal;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Azure.Provisioning;

/// <summary>
/// Utility methods for working with Bicep resources.
/// </summary>
internal static class BicepUtilities
{
    internal const string DeploymentStateIdKey = "Id";
    internal const string DeploymentStateParametersKey = "Parameters";
    internal const string DeploymentStateOutputsKey = "Outputs";
    internal const string DeploymentStateScopeKey = "Scope";
    internal const string DeploymentStateChecksumKey = "CheckSum";

    // Known values since they will be filled in by the provisioner
    private static readonly string[] s_knownParameterNames =
    [
        AzureBicepResource.KnownParameters.PrincipalName,
        AzureBicepResource.KnownParameters.PrincipalId,
        AzureBicepResource.KnownParameters.PrincipalType,
        AzureBicepResource.KnownParameters.UserPrincipalId,
        AzureBicepResource.KnownParameters.Location,
    ];

    /// <summary>
    /// Converts the parameters to a JSON object compatible with the ARM template.
    /// </summary>
    public static Task SetParametersAsync(JsonObject parameters, AzureBicepResource resource, DistributedApplicationExecutionContext executionContext, bool skipKnownValues = false, CancellationToken cancellationToken = default)
        => SetParametersAsync(parameters, resource, resource.Parameters, executionContext, skipKnownValues, cancellationToken);

    private static async Task SetParametersAsync(JsonObject parameters, AzureBicepResource resource, Dictionary<string, object?> parameterValues,
        DistributedApplicationExecutionContext executionContext, bool skipKnownValues, CancellationToken cancellationToken)
    {
        var valueProviderContext = new ValueProviderContext { ExecutionContext = executionContext, Caller = resource };

        // Convert the parameters to a JSON object
        foreach (var parameter in parameterValues)
        {
            // Execute parameter values which are deferred.
            var parameterValue = parameter.Value is Func<object?> f ? f() : parameter.Value;

            if (parameter.Key == AzureBicepResource.KnownParameters.TenantResourceSuffix && parameterValue is null)
            {
                // Unlike principal parameters, the suffix must resolve even during checksum evaluation:
                // changing it targets a different tenant-wide resource and must invalidate cached outputs.
                if (executionContext.IsRunMode)
                {
                    var optionsManager = executionContext.Services.GetRequiredService<IAzureProvisioningOptionsManager>();
                    await optionsManager.EnsureProvisioningOptionsAsync(forcePrompt: false, cancellationToken).ConfigureAwait(false);
                    parameterValue = (await optionsManager.GetProvisioningOptionsAsync(cancellationToken).ConfigureAwait(false))
                        .TenantResourceSuffix ?? string.Empty;
                }
                else
                {
                    parameterValue = executionContext.Services.GetRequiredService<IOptions<AzureProvisionerOptions>>().Value.TenantResourceSuffix ?? string.Empty;
                }
            }

            // Skip known parameters with 'null' values, like PrincipalType and PrincipalId, since they are filled in by the provisioner
            // and are not available at this time. If we don't do this, the "roles" resources will be re-deployed every run.
            if (skipKnownValues && s_knownParameterNames.Contains(parameter.Key) && parameterValue is null)
            {
                continue;
            }

            parameters[parameter.Key] = new JsonObject()
            {
                ["value"] = parameterValue switch
                {
                    string s => s,
                    IEnumerable<string> s => new JsonArray(s.Select(s => JsonValue.Create(s)).ToArray()),
                    int i => i,
                    bool b => b,
                    Guid g => g.ToString(),
                    JsonNode node => node,
                    IValueProvider v => await v.GetValueAsync(valueProviderContext, cancellationToken).ConfigureAwait(false),
                    null => null,
                    _ => throw new NotSupportedException($"The parameter value type {parameterValue.GetType()} is not supported.")
                }
            };
        }
    }

    /// <summary>
    /// Sets the scope information for a Bicep resource.
    /// </summary>
    public static async Task SetScopeAsync(JsonObject scope, AzureBicepResource resource, DistributedApplicationExecutionContext executionContext, CancellationToken cancellationToken = default)
    {
        scope.Clear();

        // Resolve the scope from the AzureBicepResource if it has already been set
        // via the ConfigureInfrastructure callback. If not, fallback to the ExistingAzureResourceAnnotation.
        var targetScope = GetExistingResourceScope(resource);
        if (targetScope is null)
        {
            scope["resourceGroup"] = null;
            return;
        }

        var valueProviderContext = new ValueProviderContext { ExecutionContext = executionContext, Caller = resource };
        if (targetScope.HasResourceGroup)
        {
            await SetScopeValueAsync(scope, "resourceGroup", targetScope.ResourceGroup, valueProviderContext, cancellationToken).ConfigureAwait(false);
        }
        await SetScopeValueAsync(scope, "subscription", targetScope.Subscription, valueProviderContext, cancellationToken).ConfigureAwait(false);
        if (targetScope.IsTenantScope)
        {
            scope["tenant"] = "current";
        }
    }

    /// <summary>
    /// Gets the checksum for a Bicep resource configuration.
    /// </summary>
    public static string GetChecksum(AzureBicepResource resource, JsonObject parameters, JsonObject? scope)
    {
        // TODO: PERF Inefficient

        // Combine the parameter values with the bicep template to create a unique value
        var input = parameters.ToJsonString() + resource.GetBicepTemplateString();
        if (scope is not null)
        {
            input += scope.ToJsonString();
        }

        // Hash the contents
        var hashedContents = Crc32.Hash(Encoding.UTF8.GetBytes(input));

        // Convert the hash to a string
        return Convert.ToHexString(hashedContents).ToLowerInvariant();
    }

    /// <summary>
    /// Gets the current checksum for a Bicep resource from deployment state.
    /// </summary>
    public static ValueTask<string?> GetCurrentChecksumAsync(AzureBicepResource resource, DeploymentStateSection section,
        DistributedApplicationExecutionContext executionContext, ILogger logger, CancellationToken cancellationToken = default)
        => GetCurrentChecksumAsync(resource, section, executionContext, logger, populateCurrentParameters: null, cancellationToken);

    public static async ValueTask<string?> GetCurrentChecksumAsync(AzureBicepResource resource, DeploymentStateSection section,
        DistributedApplicationExecutionContext executionContext, ILogger logger, Action<Dictionary<string, object?>>? populateCurrentParameters, CancellationToken cancellationToken)
    {
        if (section.Data[DeploymentStateParametersKey]?.GetValue<string>() is not { Length: > 0 } jsonString)
        {
            return null;
        }

        try
        {
            var parameters = JsonNode.Parse(jsonString)?.AsObject();
            var scope = section.Data[DeploymentStateScopeKey]?.GetValue<string>() is { Length: > 0 } scopeString
                ? JsonNode.Parse(scopeString)?.AsObject()
                : GetExistingResourceScope(resource) is not null
                    ? new JsonObject()
                    : null;

            if (parameters is null)
            {
                return null;
            }

            _ = resource.GetBicepTemplateString();

            if (populateCurrentParameters is null)
            {
                await SetParametersAsync(parameters, resource, executionContext, skipKnownValues: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var parameterValues = new Dictionary<string, object?>(resource.Parameters, resource.Parameters.Comparer);
                populateCurrentParameters(parameterValues);
                var current = new JsonObject();
                await SetParametersAsync(current, resource, parameterValues, executionContext, skipKnownValues: false, cancellationToken).ConfigureAwait(false);
                if (parameters.Count != current.Count || parameters.Any(pair => !current.ContainsKey(pair.Key)))
                {
                    return null;
                }

                // The stored checksum is order-sensitive. Keep the saved key order, but use
                // only values resolved from the current payload and provisioning context.
                foreach (var key in parameters.Select(pair => pair.Key).ToArray())
                {
                    parameters[key] = current[key]?.DeepClone();
                }
            }
            if (scope is not null)
            {
                await SetScopeAsync(scope, resource, executionContext, cancellationToken).ConfigureAwait(false);
            }

            return GetChecksum(resource, parameters, scope);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Unable to compute current checksum for resource {ResourceName}.", resource.Name);
            return null;
        }
    }

    internal static AzureBicepResourceScope? GetExistingResourceScope(AzureBicepResource resource)
    {
        if (resource is IAzureComputeEnvironmentResource &&
            resource is AzureProvisioningResource provisioningResource &&
            resource.HasAnnotationOfType<ExistingAzureResourceAnnotation>())
        {
            // The compute template chooses whether the existing reference or its supporting
            // infrastructure sets the module scope. Run callbacks before reading that scope.
            _ = provisioningResource.GetBicepTemplateString();
            return provisioningResource.Scope;
        }

        if (resource.Scope is not null)
        {
            return resource.Scope;
        }

        if (!resource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existingResource))
        {
            return null;
        }

        return AzureBicepResourceScope.FromExistingResourceAnnotation(existingResource);
    }

    private static async Task SetScopeValueAsync(JsonObject scope, string propertyName, object? value, ValueProviderContext context, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            return;
        }

        scope[propertyName] = value switch
        {
            string s => s,
            IValueProvider v => await v.GetValueAsync(context, cancellationToken).ConfigureAwait(false),
            _ => throw new NotSupportedException($"The scope {propertyName} value type {value.GetType()} is not supported.")
        };
    }
}
