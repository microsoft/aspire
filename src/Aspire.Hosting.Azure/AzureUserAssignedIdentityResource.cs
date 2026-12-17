// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.Roles;

namespace Aspire.Hosting.Azure;

/// <summary>
/// An Azure Provisioning resource that represents an Azure user assigned managed identity.
/// </summary>
public sealed class AzureUserAssignedIdentityResource(string name)
    : AzureProvisioningResource(name, ConfigureAppIdentityInfrastructure), IAppIdentityResource
{
    /// <summary>
    /// The identifier associated with the user assigned identity.
    /// </summary>
    public BicepOutputReference Id => new("id", this);

    /// <summary>
    /// The client ID of the user assigned identity.
    /// </summary>
    public BicepOutputReference ClientId => new("clientId", this);

    /// <summary>
    /// The principal ID of the user assigned identity.
    /// </summary>
    public BicepOutputReference PrincipalId => new("principalId", this);

    /// <summary>
    /// The principal name of the user assigned identity.
    /// </summary>
    public BicepOutputReference PrincipalName => new("principalName", this);

    /// <summary>
    /// The name of the user assigned identity.
    /// </summary>
    public BicepOutputReference NameOutputReference => new("name", this);

    internal List<AzureUserAssignedIdentityFederatedCredential> FederatedCredentials { get; } = [];

    private static void ConfigureAppIdentityInfrastructure(AzureResourceInfrastructure infrastructure)
    {
        var userAssignedIdentity = CreateExistingOrNewProvisionableResource(infrastructure,
            (identifier, name) =>
            {
                var resource = UserAssignedIdentity.FromExisting(identifier);
                resource.Name = name;
                return resource;
            },
            (infrastructure) =>
            {
                var identityName = Infrastructure.NormalizeBicepIdentifier(infrastructure.AspireResource.Name);
                var resource = new UserAssignedIdentity(identityName);
                return resource;
            });

        infrastructure.Add(userAssignedIdentity);

        infrastructure.Add(new ProvisioningOutput("id", typeof(string)) { Value = userAssignedIdentity.Id.ToBicepExpression() });
        infrastructure.Add(new ProvisioningOutput("clientId", typeof(string)) { Value = userAssignedIdentity.ClientId.ToBicepExpression() });
        infrastructure.Add(new ProvisioningOutput("principalId", typeof(string)) { Value = userAssignedIdentity.PrincipalId.ToBicepExpression() });
        infrastructure.Add(new ProvisioningOutput("principalName", typeof(string)) { Value = userAssignedIdentity.Name.ToBicepExpression() });
        infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = userAssignedIdentity.Name.ToBicepExpression() });

        AddFederatedCredentials(infrastructure, userAssignedIdentity);
    }

    private static void AddFederatedCredentials(AzureResourceInfrastructure infrastructure, UserAssignedIdentity userAssignedIdentity)
    {
        var credentials = ((AzureUserAssignedIdentityResource)infrastructure.AspireResource).FederatedCredentials;
        if (credentials.Count == 0)
        {
            return;
        }

        // Resolve every issuer and subject before naming the credential resources. Parameter-backed values add Bicep
        // parameters, and a parameter can have a name such as "federatedCredential0" that a resource must not reuse.
        var resolvedCredentials = credentials
            .Select(credential => (
                Credential: credential,
                Issuer: GetIssuerProvisioningValue(credential.Issuer, infrastructure),
                Subject: GetProvisioningValue(credential.Subject, infrastructure)))
            .ToList();

        // Parameters, variables and resources share one Bicep namespace, so reserve every named construct except
        // outputs, which have their own. Explicit WithParameter keys are declared as Bicep parameters only after this
        // callback runs, so reserve those too.
        var usedIdentifiers = infrastructure.GetProvisionableResources()
            .OfType<NamedProvisionableConstruct>()
            .Where(construct => construct is not ProvisioningOutput)
            .Select(construct => construct.BicepIdentifier)
            .Concat(infrastructure.AspireResource.Parameters.Keys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        FederatedIdentityCredential? previousCredential = null;

        for (var index = 0; index < resolvedCredentials.Count; index++)
        {
            var (credential, issuer, subject) = resolvedCredentials[index];
            var identifier = AllocateIdentifier(usedIdentifiers, $"federatedCredential{index}");
            var provisionableCredential = new FederatedIdentityCredential(identifier)
            {
                Parent = userAssignedIdentity,
                Name = credential.Name,
                IssuerUri = issuer,
                Subject = subject
            };

            provisionableCredential.Audiences.Add(credential.Audience ?? GetDefaultAudience());

            if (previousCredential is not null)
            {
                provisionableCredential.DependsOn.Add(previousCredential);
            }

            infrastructure.Add(provisionableCredential);
            previousCredential = provisionableCredential;
        }
    }

    private static string AllocateIdentifier(HashSet<string> usedIdentifiers, string baseIdentifier)
    {
        var identifier = Infrastructure.NormalizeBicepIdentifier(baseIdentifier);
        for (var suffix = 2; !usedIdentifiers.Add(identifier); suffix++)
        {
            identifier = Infrastructure.NormalizeBicepIdentifier($"{baseIdentifier}_{suffix}");
        }

        return identifier;
    }

    private static BicepValue<string> GetProvisioningValue(object value, AzureResourceInfrastructure infrastructure)
    {
        return value switch
        {
            string literal => new BicepValue<string>(literal),
            ParameterResource parameter => parameter.AsProvisioningParameter(infrastructure),
            ReferenceExpression expression => expression.AsProvisioningParameter(infrastructure),
            _ => throw new ArgumentException("Value must be a string, parameter, or reference expression.", nameof(value))
        };
    }

    private static BicepValue<Uri> GetIssuerProvisioningValue(object value, AzureResourceInfrastructure infrastructure)
    {
        return value switch
        {
            string literal => new StringLiteralExpression(literal),
            ParameterResource parameter => parameter.AsProvisioningParameter(infrastructure),
            ReferenceExpression expression => expression.AsProvisioningParameter(infrastructure),
            _ => throw new ArgumentException("Value must be a string, parameter, or reference expression.", nameof(value))
        };
    }

    private static BicepValue<string> GetDefaultAudience()
    {
        // The target Azure cloud determines the token-exchange audience; the issuer is an external identity provider.
        // See https://learn.microsoft.com/entra/workload-id/workload-identity-federation-config-app-trust-managed-identity.
        var environmentName = new MemberExpression(
            new FunctionCallExpression(new IdentifierExpression("environment")),
            "name");

        (string EnvironmentName, string Audience)[] audiences =
        [
            ("AzureCloud", "api://AzureADTokenExchange"),
            ("AzureUSGovernment", "api://AzureADTokenExchangeUSGov"),
            ("AzureChinaCloud", "api://AzureADTokenExchangeChina"),
        ];

        // Build the conditional chain from the last entry outward so the first entry is the first check.
        BicepExpression result = new FunctionCallExpression(
            new IdentifierExpression("fail"),
            new StringLiteralExpression("Specify an audience for federated identity credentials when deploying to an unsupported Azure cloud."));
        for (var i = audiences.Length - 1; i >= 0; i--)
        {
            result = new ConditionalExpression(
                new BinaryExpression(environmentName, BinaryBicepOperator.Equal, new StringLiteralExpression(audiences[i].EnvironmentName)),
                new StringLiteralExpression(audiences[i].Audience),
                result);
        }

        return result;
    }

    /// <inheritdoc/>
    public override ProvisionableResource AddAsExistingResource(AzureResourceInfrastructure infra)
    {
        var bicepIdentifier = this.GetBicepIdentifier();
        var resources = infra.GetProvisionableResources();
        
        // Check if a UserAssignedIdentity with the same identifier already exists
        var existingStore = resources.OfType<UserAssignedIdentity>().SingleOrDefault(store => store.BicepIdentifier == bicepIdentifier);
        
        if (existingStore is not null)
        {
            return existingStore;
        }
        
        // Create and add new resource if it doesn't exist
        var store = UserAssignedIdentity.FromExisting(bicepIdentifier);

        if (!TryApplyExistingResourceAnnotation(
            this,
            infra,
            store))
        {
            store.Name = PrincipalName.AsProvisioningParameter(infra);
        }

        infra.Add(store);
        return store;
    }
}

internal sealed record AzureUserAssignedIdentityFederatedCredential(
    string Name,
    object Issuer,
    object Subject,
    string? Audience);
