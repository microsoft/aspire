// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Hashing;
using System.Text;
using System.Text.Json;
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
    public static Task SetParametersAsync(JsonObject parameters, AzureBicepResource resource, DistributedApplicationExecutionContext executionContext, bool skipKnownValues = false, CancellationToken cancellationToken = default) =>
        SetParametersAsync(parameters, resource, resource.Parameters, executionContext, skipKnownValues, cancellationToken);

    private static async Task SetParametersAsync(JsonObject parameters, AzureBicepResource resource, IReadOnlyDictionary<string, object?> bindings,
        DistributedApplicationExecutionContext executionContext, bool skipKnownValues, CancellationToken cancellationToken)
    {
        var valueProviderContext = new ValueProviderContext { ExecutionContext = executionContext, Caller = resource };

        // Convert the parameters to a JSON object
        foreach (var parameter in bindings)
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
                    JsonNode node => node.DeepClone(),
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
    public static ValueTask<string?> GetCurrentChecksumAsync(AzureBicepResource resource, DeploymentStateSection section, DistributedApplicationExecutionContext executionContext, ILogger logger, CancellationToken cancellationToken = default) =>
        GetCurrentChecksumAsync(resource, section, executionContext, logger, deploymentContext: null, cancellationToken);

    internal static async ValueTask<string?> GetCurrentChecksumAsync(AzureBicepResource resource, DeploymentStateSection section, DistributedApplicationExecutionContext executionContext, ILogger logger, ProvisioningContext? deploymentContext, CancellationToken cancellationToken)
    {
        if (!TryReadCachedObject(section.Data[DeploymentStateParametersKey], out var parameters) ||
            !TryReadCachedObject(section.Data[DeploymentStateScopeKey], out var scope))
        {
            logger.LogDebug("Cached Bicep parameters or scope for resource {ResourceName} are malformed.", resource.Name);
            return null;
        }

        if (parameters is null)
        {
            return null;
        }

        try
        {
            _ = resource.GetBicepTemplateString();

            IReadOnlyDictionary<string, object?> bindings = resource.Parameters;
            if (deploymentContext is not null)
            {
                var current = new Dictionary<string, object?>(resource.Parameters, resource.Parameters.Comparer);
                PopulateWellKnownParameters(current, resource.HasLocationParameter, deploymentContext);
                if (parameters.Count != current.Count || current.Keys.Any(key => !parameters.ContainsKey(key)))
                {
                    logger.LogDebug("Cached Bicep parameter bindings changed for resource {ResourceName}.", resource.Name);
                    return null;
                }

                bindings = current;
            }

            // Replace values in the saved object's order so a change in binding order alone
            // does not invalidate a previously deployed template.
            await SetParametersAsync(parameters, resource, bindings, executionContext, skipKnownValues: deploymentContext is null, cancellationToken).ConfigureAwait(false);
            if (scope is null && GetExistingResourceScope(resource) is not null)
            {
                scope = new JsonObject();
            }
            if (scope is not null)
            {
                await SetScopeAsync(scope, resource, executionContext, cancellationToken).ConfigureAwait(false);
            }

            return GetChecksum(resource, parameters, scope);
        }
        catch (Exception ex) when (deploymentContext is null)
        {
            logger.LogDebug(ex, "Unable to compute current checksum for resource {ResourceName}.", resource.Name);
            return null;
        }
    }

    private static bool TryReadCachedObject(JsonNode? field, out JsonObject? value)
    {
        value = null;
        if (field is null)
        {
            return true;
        }
        if (field is not JsonValue cached || !cached.TryGetValue<string>(out var json))
        {
            return false;
        }
        if (string.IsNullOrEmpty(json))
        {
            return true;
        }

        try
        {
            // Deployment state stores the serialized object as a string, e.g.
            // Parameters = "{\"location\":{\"value\":\"westus2\"}}".
            value = JsonNode.Parse(json) as JsonObject;
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Supplies the context-dependent bindings required by Bicep provisioning.
    /// </summary>
    internal static void PopulateWellKnownParameters(Dictionary<string, object?> bindings, bool hasLocationParameter, ProvisioningContext context)
    {
        static void ValidateUnknownPrincipalParameter(ProvisioningContext context)
        {
            // Published artifacts bind application principal parameters from their outer template
            // because the application identity can differ from the deployment credential.
            if (context.ExecutionContext.IsPublishMode)
            {
                throw new InvalidOperationException("An Azure principal parameter was not supplied a value. Ensure you are using an environment that supports role assignments, for example AddAzureContainerAppEnvironment.");
            }
        }

        if (bindings.TryGetValue(AzureBicepResource.KnownParameters.PrincipalId, out var principalId) && principalId is null)
        {
            ValidateUnknownPrincipalParameter(context);
            bindings[AzureBicepResource.KnownParameters.PrincipalId] = context.Principal.Id;
        }

        var hasUserPrincipalId = bindings.TryGetValue(AzureBicepResource.KnownParameters.UserPrincipalId, out var userPrincipalId);
        if (hasUserPrincipalId && userPrincipalId is null)
        {
            // Direct deploy has no outer template. Bind the identity that performs data-plane operations.
            bindings[AzureBicepResource.KnownParameters.UserPrincipalId] = context.Principal.Id;
        }

        if (bindings.TryGetValue(AzureBicepResource.KnownParameters.PrincipalName, out var principalName) && principalName is null)
        {
            ValidateUnknownPrincipalParameter(context);
            bindings[AzureBicepResource.KnownParameters.PrincipalName] = context.Principal.Name;
        }

        if (bindings.TryGetValue(AzureBicepResource.KnownParameters.PrincipalType, out var principalType) && principalType is null)
        {
            if (hasUserPrincipalId && userPrincipalId is not null)
            {
                throw new InvalidOperationException(
                    $"The Azure parameter '{AzureBicepResource.KnownParameters.PrincipalType}' must be supplied when " +
                    $"'{AzureBicepResource.KnownParameters.UserPrincipalId}' is provided explicitly.");
            }

            if (!hasUserPrincipalId)
            {
                ValidateUnknownPrincipalParameter(context);
            }

            // Use the credential's principal type. Hardcoding "User" breaks role assignment
            // when the AppHost runs under a service principal. See https://github.com/microsoft/aspire/issues/13933.
            bindings[AzureBicepResource.KnownParameters.PrincipalType] = context.Principal.Type;
        }

        if (hasLocationParameter &&
            (!bindings.TryGetValue(AzureBicepResource.KnownParameters.Location, out var location) || location is null))
        {
            bindings[AzureBicepResource.KnownParameters.Location] = context.Location.Name;
        }
    }

    internal static AzureBicepResourceScope? GetExistingResourceScope(AzureBicepResource resource)
    {
        if (HasScopeFromComputeTemplate(resource))
        {
            // The compute template chooses whether the existing reference or its supporting
            // infrastructure sets the module scope. Run callbacks before reading that scope.
            _ = resource.GetBicepTemplateString();
        }

        return GetConfiguredScope(resource);
    }

    internal static AzureBicepResourceScope? GetConfiguredScope(AzureBicepResource resource)
    {
        if (resource.Scope is not null || HasScopeFromComputeTemplate(resource))
        {
            return resource.Scope;
        }

        if (!resource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existingResource))
        {
            return null;
        }

        return AzureBicepResourceScope.FromExistingResourceAnnotation(existingResource);
    }

    private static bool HasScopeFromComputeTemplate(AzureBicepResource resource) =>
        resource is IAzureComputeEnvironmentResource and AzureProvisioningResource &&
        resource.HasAnnotationOfType<ExistingAzureResourceAnnotation>();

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
