// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE004 // Bicep extension declarations are experimental.

using System.Diagnostics;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting.Azure;

/// <summary>
/// An Aspire resource that supports use of Azure Provisioning APIs to create Azure resources.
/// </summary>
/// <param name="name">The name of the resource in the Aspire application model.</param>
/// <param name="configureInfrastructure">Callback to configure the Azure resources.</param>
public class AzureProvisioningResource(string name, Action<AzureResourceInfrastructure> configureInfrastructure)
    : AzureBicepResource(name, templateFile: $"{name}.module.bicep")
{
    private HashSet<AzureRoleAssignmentResource>? _roleAssignmentResources;
    private bool _existingResourceUsesModuleScope;

    internal void RegisterRoleAssignmentScope(AzureRoleAssignmentResource roleAssignment)
    {
        (_roleAssignmentResources ??= []).Add(roleAssignment);
        roleAssignment.Scope = GetResourceReferenceScope(this);
        // Existing-resource names can be literals rather than output references. Retain an
        // explicit dependency so the target's callbacks finish before role deployment reads Scope.
        roleAssignment.References.Add(this);
    }

    /// <summary>
    /// Callback for configuring the Azure resources.
    /// </summary>
    public Action<AzureResourceInfrastructure> ConfigureInfrastructure { get; internal set; } = configureInfrastructure ?? throw new ArgumentNullException(nameof(configureInfrastructure));

    /// <summary>
    /// Gets or sets the <see cref="global::Azure.Provisioning.ProvisioningBuildOptions"/> which contains common settings and
    /// functionality for building Azure resources.
    /// </summary>
    public ProvisioningBuildOptions? ProvisioningBuildOptions { get; set; }

    /// <summary>
    /// Adds a new <see cref="ProvisionableResource"/> into <paramref name="infra"/>. The new resource
    /// represents a reference to the current <see cref="AzureProvisioningResource"/> via https://learn.microsoft.com/azure/azure-resource-manager/bicep/existing-resource.
    /// </summary>
    /// <param name="infra">The <see cref="AzureResourceInfrastructure"/> to add the existing resource into.</param>
    /// <returns>A new <see cref="ProvisionableResource"/>, typically using the FromExisting method on the derived <see cref="ProvisionableResource"/> class.</returns>
    public virtual ProvisionableResource AddAsExistingResource(AzureResourceInfrastructure infra) => throw new NotImplementedException();

    /// <summary>
    /// Adds role assignments to this Azure resource.
    /// </summary>
    /// <param name="roleAssignmentContext">The context containing information about the role assignments and what principal to use.</param>
    public virtual void AddRoleAssignments(IAddRoleAssignmentsContext roleAssignmentContext)
    {
        var infra = roleAssignmentContext.Infrastructure;
        var prefix = this.GetBicepIdentifier();
        var existingResource = AddAsExistingResource(infra);

        foreach (var role in roleAssignmentContext.Roles)
        {
            infra.Add(
                CreateRoleAssignment(
                    prefix,
                    existingResource,
                    role.Id,
                    role.Name,
                    roleAssignmentContext.PrincipalType,
                    roleAssignmentContext.PrincipalId));
        }
    }

    private static RoleAssignment CreateRoleAssignment(string prefix, ProvisionableResource scope, string roleId, string roleName, BicepValue<RoleManagementPrincipalType> principalType, BicepValue<Guid> principalId)
    {
        var raName = Infrastructure.NormalizeBicepIdentifier($"{prefix}_{roleName}");
        var id = new MemberExpression(new IdentifierExpression(scope.BicepIdentifier), "id");

        return new RoleAssignment(raName)
        {
            Name = BicepFunction.CreateGuid(id, principalId, BicepFunction.GetSubscriptionResourceId("Microsoft.Authorization/roleDefinitions", roleId)),
            Scope = new IdentifierExpression(scope.BicepIdentifier),
            PrincipalType = principalType,
            RoleDefinitionId = BicepFunction.GetSubscriptionResourceId("Microsoft.Authorization/roleDefinitions", roleId),
            PrincipalId = principalId
        };
    }

    /// <inheritdoc/>
    public override BicepTemplateFile GetBicepTemplateFile(string? directory = null, bool deleteTemporaryFileOnDispose = true)
    {
        var infrastructure = new AzureResourceInfrastructure(this, Name);

        ConfigureInfrastructure(infrastructure);

        if (this is IAzureComputeEnvironmentResource)
        {
            var embeddedCompute = infrastructure.GetProvisionableResources().OfType<ProvisionableResource>()
                .Where(resource => resource.IsExistingResource is not true && IsEmbeddedComputeType(resource.ResourceType.ToString()))
                .ToArray();
            _embeddedCompute = embeddedCompute.Length == 0
                ? EmbeddedComputeKind.None
                : embeddedCompute.All(IsAspireDashboard) ? EmbeddedComputeKind.DashboardOnly : EmbeddedComputeKind.Other;
        }

        // Scope can change in a customization callback after role preparation. Keep the role
        // modules aligned without running callbacks early or rebuilding shared provisioning values.
        if (_roleAssignmentResources is { } roleAssignments)
        {
            var scope = GetResourceReferenceScope(this);
            foreach (var roleAssignment in roleAssignments)
            {
                roleAssignment.Scope = scope;
            }
        }

        EnsureParametersAlign(infrastructure);

        var plan = infrastructure.Build(ProvisioningBuildOptions);
        HasLocationParameter = infrastructure.GetParameters().Any(parameter => parameter.BicepIdentifier == KnownParameters.Location);
        var compilation = plan.Compile();
        Debug.Assert(compilation.Count == 1);
        var compiledBicep = compilation.First();

        // Azure.Provisioning 1.6 has no extension statement and its statement AST cannot be extended externally.
        // Emit only this missing declaration here; resources, parameters, outputs, and escaping use the SDK.
        // https://github.com/Azure/azure-sdk-for-net/blob/Azure.Provisioning_1.6.0/sdk/provisioning/Azure.Provisioning/src/ProvisioningPlan.cs
        var source = new StringBuilder();
        foreach (var (alias, reference) in infrastructure.BicepExtensions)
        {
            Infrastructure.ValidateBicepIdentifier(alias, nameof(AzureResourceInfrastructure.BicepExtensions));
            ArgumentException.ThrowIfNullOrWhiteSpace(reference, nameof(AzureResourceInfrastructure.BicepExtensions));
            source.Append("extension ").Append(new StringLiteralExpression(reference)).Append(" as ").AppendLine(alias).AppendLine();
        }
        source.Append(compiledBicep.Value);

        var generationPath = s_temporaryStorage.CreateTempSubdirectory("aspire").FullName;
        var moduleSourcePath = Path.Combine(generationPath, "main.bicep");
        File.WriteAllText(moduleSourcePath, source.ToString());

        var moduleDestinationPath = Path.Combine(directory ?? generationPath, $"{Name}.module.bicep");
        File.Copy(moduleSourcePath, moduleDestinationPath, true);

        return new BicepTemplateFile(moduleDestinationPath, directory is null);
    }

    private string? _generatedBicep;
    private EmbeddedComputeKind _embeddedCompute;

    internal EmbeddedComputeKind GetEmbeddedCompute()
    {
        // Inspect the generated environment, including infrastructure customizations, rather than
        // assuming a setting such as EnableDashboard always creates a resource in the template.
        _ = GetBicepTemplateString();
        return _embeddedCompute;
    }

    // Identify the Aspire dashboard by the literal values the compute environments emit, so a
    // customization that changes or replaces the dashboard is treated as other embedded compute:
    //   Container Apps: Microsoft.App/managedEnvironments/dotNetComponents with componentType 'AspireDashboard'
    //   App Service:    Microsoft.Web/sites with kind 'app,linux,aspiredashboard'
    private static bool IsAspireDashboard(ProvisionableResource resource)
    {
        var resourceType = resource.ResourceType.ToString();
        if (resourceType.Equals("Microsoft.App/managedEnvironments/dotNetComponents", StringComparison.OrdinalIgnoreCase))
        {
            return HasLiteralValue(resource, "ComponentType", value => value.Equals("AspireDashboard", StringComparison.OrdinalIgnoreCase));
        }

        if (resourceType.Equals("Microsoft.Web/sites", StringComparison.OrdinalIgnoreCase))
        {
            return HasLiteralValue(resource, "Kind", value =>
                value.Split(',', StringSplitOptions.TrimEntries).Contains("aspiredashboard", StringComparer.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool HasLiteralValue(ProvisionableResource resource, string propertyName, Func<string, bool> predicate) =>
        resource.ProvisionableProperties.TryGetValue(propertyName, out var property) &&
        property.Kind == BicepValueKind.Literal &&
        property.LiteralValue?.ToString() is { } value &&
        predicate(value);

    private static bool IsEmbeddedComputeType(string resourceType) =>
        resourceType.Equals("Microsoft.Web/sites", StringComparison.OrdinalIgnoreCase) ||
        resourceType.StartsWith("Microsoft.Web/sites/", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("Microsoft.App/containerApps", StringComparison.OrdinalIgnoreCase) ||
        resourceType.StartsWith("Microsoft.App/containerApps/", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("Microsoft.App/jobs", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("Microsoft.App/managedEnvironments/dotNetComponents", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override string GetBicepTemplateString()
    {
        if (_generatedBicep is null)
        {
            var template = GetBicepTemplateFile();
            _generatedBicep = File.ReadAllText(template.Path);
        }

        return _generatedBicep;
    }

    /// <summary>
    /// Encapsulates the logic for creating an existing or new <see cref="ProvisionableResource"/>
    /// based on whether or not the <see cref="ExistingAzureResourceAnnotation" /> exists on the resource.
    /// </summary>
    /// <typeparam name="T">The type of <see cref="ProvisionableResource"/> to produce.</typeparam>
    /// <param name="infrastructure">The <see cref="AzureResourceInfrastructure"/> that will contain the <see cref="ProvisionableResource"/>.</param>
    /// <param name="createExisting">A callback to create the existing resource.</param>
    /// <param name="createNew">A callback to create the new resource.</param>
    /// <returns>The provisioned resource.</returns>
    public static T CreateExistingOrNewProvisionableResource<T>(AzureResourceInfrastructure infrastructure, Func<string, BicepValue<string>, T> createExisting, Func<AzureResourceInfrastructure, T> createNew)
        where T : ProvisionableResource
    {
        ArgumentNullException.ThrowIfNull(infrastructure);
        ArgumentNullException.ThrowIfNull(createExisting);
        ArgumentNullException.ThrowIfNull(createNew);

        T provisionedResource;
        if (infrastructure.AspireResource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existingAnnotation))
        {
            var existingResourceName = existingAnnotation.Name is ParameterResource nameParameter
                ? nameParameter.AsProvisioningParameter(infrastructure)
                : existingAnnotation.Name is BicepOutputReference nameOutputReference
                    ? nameOutputReference.AsProvisioningParameter(infrastructure)
                    : new BicepValue<string>((string)existingAnnotation.Name);
            provisionedResource = createExisting(infrastructure.AspireResource.GetBicepIdentifier(), existingResourceName);
            if (AzureBicepResourceScope.FromExistingResourceAnnotation(existingAnnotation) is { } scope)
            {
                infrastructure.AspireResource.Scope ??= scope;
            }
            infrastructure.AspireResource._existingResourceUsesModuleScope = true;
        }
        else
        {
            provisionedResource = createNew(infrastructure);
        }
        infrastructure.Add(provisionedResource);
        return provisionedResource;
    }

    /// <summary>
    /// Attempts to apply the name and (optionally) the resource group scope for the <see cref="ProvisionableResource"/>
    /// from an <see cref="ExistingAzureResourceAnnotation"/> attached to <paramref name="aspireResource"/>.
    /// </summary>
    /// <param name="aspireResource">The Aspire resource that may have an <see cref="ExistingAzureResourceAnnotation"/>.</param>
    /// <param name="infra">The infrastructure used for converting parameters into provisioning expressions.</param>
    /// <param name="provisionableResource">The <see cref="ProvisionableResource"/> resource to configure.</param>
    /// <returns><see langword="true"/> if an <see cref="ExistingAzureResourceAnnotation"/> was present and applied; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// When the annotation includes a resource group, a synthetic <c>scope</c> property is added to the resource's
    /// provisionable properties to correctly scope the existing resource in the generated Bicep.
    /// The caller is responsible for setting a generated name when the method returns <see langword="false"/>.
    /// </remarks>
    public static bool TryApplyExistingResourceAnnotation(IAzureResource aspireResource, AzureResourceInfrastructure infra, ProvisionableResource provisionableResource)
    {
        ArgumentNullException.ThrowIfNull(aspireResource);
        ArgumentNullException.ThrowIfNull(infra);
        ArgumentNullException.ThrowIfNull(provisionableResource);

        if (!aspireResource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existingAnnotation))
        {
            return false;
        }

        var existingResourceName = existingAnnotation.Name switch
        {
            ParameterResource nameParameter => nameParameter.AsProvisioningParameter(infra),
            BicepOutputReference nameOutputReference => nameOutputReference.AsProvisioningParameter(infra),
            string s => new BicepValue<string>(s),
            _ => throw new NotSupportedException($"Existing resource name type '{existingAnnotation.Name.GetType()}' is not supported.")
        };

        ((IBicepValue)existingResourceName).Self = new BicepValueReference(provisionableResource, "Name", ["name"]);
        provisionableResource.ProvisionableProperties["name"] = existingResourceName;

        var isSourceTemplate = ReferenceEquals(aspireResource, infra.AspireResource);
        if (aspireResource is AzureProvisioningResource source &&
            source is IAzureComputeEnvironmentResource &&
            !isSourceTemplate)
        {
            // Materialize the source, not the consumer: its callbacks determine whether the
            // existing resource uses the module scope or an independently scoped declaration.
            _ = source.GetBicepTemplateString();
        }

        // Keep the source declaration scoped even if it matches the current module scope:
        // callbacks can still move the module. Group-only declarations inherit its final
        // subscription; only cross-template consumers need that subscription explicitly.
        var isComputeSourceTemplate = isSourceTemplate && aspireResource is IAzureComputeEnvironmentResource;
        var resourceScope = isComputeSourceTemplate
            ? AzureBicepResourceScope.FromExistingResourceAnnotation(existingAnnotation)
            : GetResourceReferenceScope(aspireResource);
        if (resourceScope is { } scope &&
            (isComputeSourceTemplate || !ScopeEquals(scope, infra.AspireResource.Scope)))
        {
            SetScopeProperty(provisionableResource, CreateScopeExpression(scope, infra));
        }

        return true;
    }

    private static AzureBicepResourceScope? GetResourceReferenceScope(IAzureResource resource)
    {
        var moduleScope = (resource as AzureBicepResource)?.Scope;
        var annotationScope = resource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var annotation)
            ? AzureBicepResourceScope.FromExistingResourceAnnotation(annotation)
            : null;

        if (resource is not IAzureComputeEnvironmentResource ||
            resource is AzureProvisioningResource { _existingResourceUsesModuleScope: true })
        {
            return moduleScope ?? annotationScope;
        }

        // Existing compute can live separately from supporting infrastructure. Resolve its full
        // scope here so references in other modules inherit the compute module's subscription.
        if (annotationScope is { HasResourceGroup: true, Subscription: null } &&
            moduleScope?.Subscription is { } subscription)
        {
            return new AzureBicepResourceScope(annotationScope.ResourceGroup, subscription);
        }

        return annotationScope ?? moduleScope;
    }

    private static bool ScopeEquals(AzureBicepResourceScope expected, AzureBicepResourceScope? actual)
    {
        return actual is not null &&
            expected.HasResourceGroup == actual.HasResourceGroup &&
            (!expected.HasResourceGroup || ScopeValueEquals(expected.ResourceGroup, actual.ResourceGroup)) &&
            ScopeValueEquals(expected.Subscription, actual.Subscription) &&
            expected.IsTenantScope == actual.IsTenantScope;
    }

    private static bool ScopeValueEquals(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.GetType() == right.GetType() && left.Equals(right);
    }

    private static BicepValue<string> CreateScopeExpression(AzureBicepResourceScope scope, AzureResourceInfrastructure infra)
    {
        if (scope.IsTenantScope)
        {
            return new FunctionCallExpression(new IdentifierExpression("tenant"));
        }

        if (scope.HasResourceGroup && scope.Subscription is not null)
        {
            return (scope.Subscription, scope.ResourceGroup) switch
            {
                (string subscription, string resourceGroup) => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), new StringLiteralExpression(subscription), new StringLiteralExpression(resourceGroup)),
                (string subscription, ParameterResource resourceGroup) => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), new StringLiteralExpression(subscription), resourceGroup.AsProvisioningParameter(infra).Value.Compile()),
                (ParameterResource subscription, string resourceGroup) => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), subscription.AsProvisioningParameter(infra).Value.Compile(), new StringLiteralExpression(resourceGroup)),
                (ParameterResource subscription, ParameterResource resourceGroup) => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), subscription.AsProvisioningParameter(infra).Value.Compile(), resourceGroup.AsProvisioningParameter(infra).Value.Compile()),
                _ => throw new NotSupportedException($"Scope value types '{scope.Subscription.GetType()}' and '{scope.ResourceGroup.GetType()}' are not supported.")
            };
        }

        if (scope.HasResourceGroup)
        {
            return scope.ResourceGroup switch
            {
                string resourceGroup => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), new StringLiteralExpression(resourceGroup)),
                ParameterResource resourceGroup => new FunctionCallExpression(new IdentifierExpression("resourceGroup"), resourceGroup.AsProvisioningParameter(infra).Value.Compile()),
                _ => throw new NotSupportedException($"Resource group type '{scope.ResourceGroup.GetType()}' is not supported.")
            };
        }

        if (scope.Subscription is not null)
        {
            return scope.Subscription switch
            {
                string subscription => new FunctionCallExpression(new IdentifierExpression("subscription"), new StringLiteralExpression(subscription)),
                ParameterResource subscription => new FunctionCallExpression(new IdentifierExpression("subscription"), subscription.AsProvisioningParameter(infra).Value.Compile()),
                _ => throw new NotSupportedException($"Subscription type '{scope.Subscription.GetType()}' is not supported.")
            };
        }

        throw new InvalidOperationException("The Azure Bicep resource scope must specify a resource group, subscription, or tenant scope.");
    }

    private static void SetScopeProperty(ProvisionableResource provisionableResource, BicepValue<string> scope)
    {
        // HACK: This is a dance we do to set extra properties using Azure.Provisioning
        // will be resolved if we ever get https://github.com/Azure/azure-sdk-for-net/issues/47980
        var expression = scope.Compile();
        var value = new BicepValue<string>(expression);
        ((IBicepValue)value).Self = new BicepValueReference(provisionableResource, "Scope", ["scope"]);
        provisionableResource.ProvisionableProperties["scope"] = value;
    }

    private void EnsureParametersAlign(AzureResourceInfrastructure infrastructure)
    {
        // WARNING: GetParameters currently returns more than one instance of the same
        //          parameter. Its the only API that gives us what we need (a list of
        //          parameters. Here we find all the distinct parameters by name and
        //          put them into a dictionary for quick lookup so we don't need to scan
        //          through the parameter enumerable each time.
        var infrastructureParameters = infrastructure.GetParameters();
        var distinctInfrastructureParameters = infrastructureParameters.DistinctBy(p => p.BicepIdentifier);
        var distinctInfrastructureParametersLookup = distinctInfrastructureParameters.ToDictionary(p => p.BicepIdentifier);

        foreach (var aspireParameter in this.Parameters)
        {
            if (distinctInfrastructureParametersLookup.ContainsKey(aspireParameter.Key))
            {
                continue;
            }

#pragma warning disable CS0618 // Type or member is obsolete
            var isSecure = aspireParameter.Value is ParameterResource { Secret: true } || aspireParameter.Value is BicepSecretOutputReference;
#pragma warning restore CS0618 // Type or member is obsolete
            var parameter = new ProvisioningParameter(aspireParameter.Key, typeof(string)) { IsSecure = isSecure };
            infrastructure.Add(parameter);
        }

        // Add any "known" parameters the infrastructure is using to our Parameters
        // (except for 'location' because that is always inferred and shouldn't be in the manifest)
        foreach (var infrastructureParameter in distinctInfrastructureParameters)
        {
            if (KnownParameters.IsKnownParameterName(infrastructureParameter.BicepIdentifier) && infrastructureParameter.BicepIdentifier != KnownParameters.Location)
            {
                Parameters.TryAdd(infrastructureParameter.BicepIdentifier, null);
            }
        }
    }
}

internal enum EmbeddedComputeKind
{
    None,
    DashboardOnly,
    Other
}
