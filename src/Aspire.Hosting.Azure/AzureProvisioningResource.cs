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
        source.Append(SuppressUnusedAzdParameters(compiledBicep.Value, Parameters));

        var temporaryDirectory = directory is null ? s_temporaryStorage.CreateTempSubdirectory("aspire").FullName : null;
        var modulePath = Path.Combine(directory ?? temporaryDirectory!, $"{Name}.module.bicep");
        File.WriteAllText(modulePath, source.ToString());

        return new BicepTemplateFile(modulePath, deleteFileOnDispose: false)
        {
            DirectoryToDelete = deleteTemporaryFileOnDispose ? temporaryDirectory : null
        };
    }

    private string? _generatedBicep;

    /// <inheritdoc />
    public override string GetBicepTemplateString()
    {
        if (_generatedBicep is null)
        {
            using var template = GetBicepTemplateFile();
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
            var isSecure = AzureProvisioningResourceExtensions.ContainsSecret(aspireParameter.Value) || aspireParameter.Value is BicepSecretOutputReference;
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

    // Aspire emits certain parameters unconditionally for azd compatibility and Azure.Provisioning's
    // LocationPropertyResolver even when a generated module does not reference them:
    //   - `location` (AzureResourceInfrastructure, required by azd for every module)
    //   - `userPrincipalId` (Container Apps / App Service / Foundry environments, required by azd)
    //   - `*_azure_container_apps_environment_default_domain` (Container Apps / Jobs, azd Dashboard URL workaround #8449)
    //   - `*_azure_container_registry_endpoint` (App Service websites, azd container registry lookup)
    //
    // Insert `#disable-next-line no-unused-params` immediately before each unused azd-compatibility `param`
    // declaration (after any `@description(...)` decorator, since Bicep applies `#disable-next-line` strictly
    // to the next line):
    //   @description('The location for the resource(s) to be deployed.')
    //   #disable-next-line no-unused-params
    //   param location string = resourceGroup().location
    //
    // Non-azd parameters are left untouched so real `no-unused-params` warnings still surface.
    // The scanner skips comments and non-interpolated string text (while still inspecting `${...}` expressions),
    // and ignores member access (`.location` and safe dereference `.?location`), declaration names
    // (`param location`, `output location`), and object property keys (`location: 'Global'`, unless
    // following `?` in a ternary expression).
    internal static string SuppressUnusedAzdParameters(string bicep, IReadOnlyDictionary<string, object?> parameters)
    {
        Dictionary<string, int>? candidateParamLineStarts = null;
        HashSet<string>? referencedCandidates = null;
        var inString = false;
        Stack<int>? interpolationBraceDepths = null;
        string? previousWord = null;
        var previousWasDot = false;
        var previousWasQuestion = false;

        var i = 0;
        while (i < bicep.Length)
        {
            if (inString)
            {
                var ch = bicep[i];
                if (ch == '\\')
                {
                    i += 2;
                    continue;
                }

                if (ch == '$' && i + 1 < bicep.Length && bicep[i + 1] == '{')
                {
                    interpolationBraceDepths ??= new Stack<int>();
                    interpolationBraceDepths.Push(0);
                    inString = false;
                    previousWord = null;
                    previousWasDot = false;
                    previousWasQuestion = false;
                    i += 2;
                    continue;
                }

                if (ch == '\'')
                {
                    inString = false;
                }

                i++;
                continue;
            }

            var current = bicep[i];

            if (char.IsWhiteSpace(current))
            {
                i++;
                continue;
            }

            if (current == '/' && i + 1 < bicep.Length && bicep[i + 1] == '/')
            {
                i = SkipToEndOfLine(bicep, i + 2);
                continue;
            }

            if (current == '/' && i + 1 < bicep.Length && bicep[i + 1] == '*')
            {
                var end = bicep.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? bicep.Length : end + 2;
                continue;
            }

            if (current == '#')
            {
                i = SkipToEndOfLine(bicep, i + 1);
                continue;
            }

            if (current == '\'' && i + 2 < bicep.Length && bicep[i + 1] == '\'' && bicep[i + 2] == '\'')
            {
                var end = bicep.IndexOf("'''", i + 3, StringComparison.Ordinal);
                i = end < 0 ? bicep.Length : end + 3;
                previousWord = null;
                previousWasDot = false;
                previousWasQuestion = false;
                continue;
            }

            if (current == '\'')
            {
                inString = true;
                previousWord = null;
                previousWasDot = false;
                previousWasQuestion = false;
                i++;
                continue;
            }

            if (current == '{' && interpolationBraceDepths is { Count: > 0 })
            {
                interpolationBraceDepths.Push(interpolationBraceDepths.Pop() + 1);
                previousWord = null;
                previousWasDot = false;
                previousWasQuestion = false;
                i++;
                continue;
            }

            if (current == '}' && interpolationBraceDepths is { Count: > 0 })
            {
                var depth = interpolationBraceDepths.Pop();
                if (depth == 0)
                {
                    inString = true;
                }
                else
                {
                    interpolationBraceDepths.Push(depth - 1);
                }

                previousWord = null;
                previousWasDot = false;
                previousWasQuestion = false;
                i++;
                continue;
            }

            if (IsIdentifierStart(current))
            {
                var start = i;
                i++;
                while (i < bicep.Length && IsIdentifierPart(bicep[i]))
                {
                    i++;
                }

                var identifier = bicep[start..i];
                if (IsAzdCompatibilityParameter(identifier))
                {
                    if (string.Equals(previousWord, "param", StringComparison.Ordinal))
                    {
                        candidateParamLineStarts ??= new Dictionary<string, int>(StringComparer.Ordinal);
                        if (!candidateParamLineStarts.ContainsKey(identifier))
                        {
                            var lineStart = bicep.LastIndexOf('\n', start);
                            candidateParamLineStarts[identifier] = lineStart < 0 ? 0 : lineStart + 1;
                        }
                    }
                    else if (!previousWasDot &&
                        !IsDeclarationKeyword(previousWord) &&
                        (previousWasQuestion || !IsFollowedByColon(bicep, i)))
                    {
                        referencedCandidates ??= new HashSet<string>(StringComparer.Ordinal);
                        referencedCandidates.Add(identifier);
                    }
                }

                previousWord = identifier;
                previousWasDot = false;
                previousWasQuestion = false;
                continue;
            }

            if (i + 1 < bicep.Length &&
                ((current == '.' && bicep[i + 1] == '?') ||
                 (current == '?' && bicep[i + 1] == '.')))
            {
                previousWord = null;
                previousWasDot = true;
                previousWasQuestion = false;
                i += 2;
                continue;
            }

            previousWord = null;
            previousWasDot = current == '.';
            previousWasQuestion = current == '?';
            i++;
        }

        if (candidateParamLineStarts is null)
        {
            return bicep;
        }

        List<int>? insertionPoints = null;
        foreach (var (name, lineStart) in candidateParamLineStarts)
        {
            if (referencedCandidates is not null && referencedCandidates.Contains(name))
            {
                continue;
            }

            if (HasUnusedParamsDisableDirectiveOnPreviousLine(bicep, lineStart))
            {
                continue;
            }

            insertionPoints ??= [];
            insertionPoints.Add(lineStart);
        }

        if (insertionPoints is null)
        {
            return bicep;
        }

        insertionPoints.Sort();
        var newLine = bicep.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var directive = $"#disable-next-line no-unused-params{newLine}";
        var builder = new StringBuilder(bicep.Length + directive.Length * insertionPoints.Count);
        var position = 0;

        foreach (var point in insertionPoints)
        {
            builder.Append(bicep, position, point - position);
            builder.Append(directive);
            position = point;
        }

        builder.Append(bicep, position, bicep.Length - position);
        return builder.ToString();

        bool IsAzdCompatibilityParameter(string parameterName) =>
            string.Equals(parameterName, KnownParameters.Location, StringComparison.Ordinal) ||
            string.Equals(parameterName, KnownParameters.UserPrincipalId, StringComparison.Ordinal) ||
            (parameterName.EndsWith("_azure_container_apps_environment_default_domain", StringComparison.Ordinal) &&
                HasOutputBinding(parameterName, "AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN")) ||
            (parameterName.EndsWith("_azure_container_registry_endpoint", StringComparison.Ordinal) &&
                HasOutputBinding(parameterName, "AZURE_CONTAINER_REGISTRY_ENDPOINT"));

        // User parameters with the same suffix keep their unused-parameter warning;
        // only parameters bound to the environment output are generated for azd compatibility.
        bool HasOutputBinding(string parameterName, string outputName) =>
            parameters.TryGetValue(parameterName, out var value) &&
            value is BicepOutputReference output &&
            string.Equals(output.Name, outputName, StringComparison.Ordinal);

        static int SkipToEndOfLine(string text, int index)
        {
            var nextNewLine = text.IndexOf('\n', index);
            return nextNewLine < 0 ? text.Length : nextNewLine + 1;
        }

        static bool IsIdentifierStart(char ch) => char.IsAsciiLetter(ch) || ch == '_';

        static bool IsIdentifierPart(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_';

        static bool IsDeclarationKeyword(string? keyword) => keyword is "param" or "var" or "output" or "resource" or "module" or "type" or "func" or "as";

        static bool IsFollowedByColon(string text, int index)
        {
            while (index < text.Length && (text[index] == ' ' || text[index] == '\t'))
            {
                index++;
            }

            return index < text.Length && text[index] == ':';
        }

        static bool HasUnusedParamsDisableDirectiveOnPreviousLine(string text, int lineStart)
        {
            if (lineStart <= 0)
            {
                return false;
            }

            var prevLineEnd = lineStart - 1;
            if (prevLineEnd > 0 && text[prevLineEnd - 1] == '\r')
            {
                prevLineEnd--;
            }

            var prevLineStart = prevLineEnd == 0 ? 0 : text.LastIndexOf('\n', prevLineEnd - 1) + 1;
            var prevLine = text.AsSpan(prevLineStart, prevLineEnd - prevLineStart).Trim();
            return prevLine.StartsWith("#disable-next-line", StringComparison.Ordinal) &&
                prevLine.Contains("no-unused-params", StringComparison.Ordinal);
        }
    }
}
