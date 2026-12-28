// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable CS0618 // Type or member is obsolete

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Azure.Provisioning;
using Aspire.Hosting.Azure.Provisioning.Internal;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Authorization;
using Azure.ResourceManager.Authorization.Models;
using Azure.ResourceManager.Resources.Deployments;
using Azure.ResourceManager.Resources.Deployments.Models;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ResourceGroupData = Azure.ResourceManager.Resources.ResourceGroupData;

namespace Aspire.Hosting.Azure.Tests;

/// <summary>
/// Test helpers for creating testable provisioning services.
/// </summary>
internal static class ProvisioningTestHelpers
{
    public static RoleAssignmentData CreateRoleAssignmentData(Guid principalId, string roleId)
    {
        return ArmAuthorizationModelFactory.RoleAssignmentData(
            roleDefinitionId: new ResourceIdentifier($"/subscriptions/12345678-1234-1234-1234-123456789012/providers/Microsoft.Authorization/roleDefinitions/{roleId}"),
            principalId: principalId);
    }

    /// <summary>
    /// Creates a test-friendly ProvisioningContext.
    /// </summary>
    public static ProvisioningContext CreateTestProvisioningContext(
        TokenCredential? credential = null,
        IArmClient? armClient = null,
        ISubscriptionResource? subscription = null,
        IResourceGroupResource? resourceGroup = null,
        ITenantResource? tenant = null,
        AzureLocation? location = null,
        AzurePrincipal? principal = null,
        DistributedApplicationExecutionContext? executionContext = null)
    {
        return new ProvisioningContext(
            credential ?? new TestTokenCredential(),
            armClient ?? new TestArmClient(),
            subscription ?? new TestSubscriptionResource(),
            resourceGroup ?? new TestResourceGroupResource(),
            tenant ?? new TestTenantResource(),
            location ?? AzureLocation.WestUS2,
            principal ?? new AzurePrincipal(Guid.NewGuid(), "test@example.com"),
            executionContext ?? new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
    }

    // Factory methods for test implementations of provisioning services interfaces
    public static IArmClientProvider CreateArmClientProvider() => new TestArmClientProvider();
    public static IArmClientProvider CreateArmClientProvider(Dictionary<string, object> deploymentOutputs) => new TestArmClientProvider(deploymentOutputs);
    public static IArmClientProvider CreateArmClientProvider(Func<string, Dictionary<string, object>> deploymentOutputsProvider) => new TestArmClientProvider(deploymentOutputsProvider);
    public static IArmClientProvider CreateArmClientProvider(IEnumerable<string> existingResourceIds) => new TestArmClientProvider(existingResourceIds: existingResourceIds);
    public static IArmClientProvider CreateArmClientProvider(IEnumerable<string> existingResourceIds, List<string> deletedResourceIds) => new TestArmClientProvider(existingResourceIds: existingResourceIds, deletedResourceIds: deletedResourceIds);
    public static IArmClientProvider CreateArmClientProvider(
        IEnumerable<string> existingResourceIds,
        List<string>? deletedResourceIds,
        IEnumerable<string>? deploymentTargetResourceIds,
        List<string>? canceledDeploymentIds,
        List<(string ResourceId, string Location)>? purgedDeletedKeyVaults = null,
        Exception? purgeDeletedKeyVaultException = null,
        bool purgeDeletedKeyVaultResult = true) => new TestArmClientProvider(
            existingResourceIds: existingResourceIds,
            deletedResourceIds: deletedResourceIds,
            deploymentTargetResourceIds: deploymentTargetResourceIds,
            canceledDeploymentIds: canceledDeploymentIds,
            purgedDeletedKeyVaults: purgedDeletedKeyVaults,
            purgeDeletedKeyVaultException: purgeDeletedKeyVaultException,
            purgeDeletedKeyVaultResult: purgeDeletedKeyVaultResult);
    public static IArmClientProvider CreateArmClientProviderForMissingResourceGroup() => new TestArmClientProvider(resourceGroupLookupReturnsNotFound: true);
    public static ITokenCredentialProvider CreateTokenCredentialProvider() => new TestTokenCredentialProvider();
    public static ISecretClientProvider CreateSecretClientProvider() => new TestSecretClientProvider(CreateTokenCredentialProvider());
    public static IBicepCompiler CreateBicepCompiler() => new TestBicepCompiler();
    public static IDeploymentStateManager CreateUserSecretsManager() => new TestUserSecretsManager();
    public static IAzurePrincipalProvider CreateAzurePrincipalProvider() => new TestAzurePrincipalProvider();
    public static TokenCredential CreateTokenCredential() => new TestTokenCredential();

    /// <summary>
    /// Creates test options for Azure provisioner.
    /// </summary>
    public static IOptions<AzureProvisionerOptions> CreateOptions(
        string? subscriptionId = "12345678-1234-1234-1234-123456789012",
        string? location = "westus2",
        string? resourceGroup = "test-rg")
    {
        var options = new AzureProvisionerOptions
        {
            SubscriptionId = subscriptionId,
            Location = location,
            ResourceGroup = resourceGroup
        };
        return Options.Create(options);
    }

    public static IOptions<PublishingOptions> CreatePublishingOptions(
        string? outputPath = null)
    {
        var options = new PublishingOptions
        {
            OutputPath = outputPath,
        };
        return Options.Create(options);
    }

    /// <summary>
    /// Creates a test host environment.
    /// </summary>
    public static IHostEnvironment CreateEnvironment()
    {
        var environment = new TestHostEnvironment
        {
            ApplicationName = "TestApp"
        };
        return environment;
    }

    /// <summary>
    /// Creates a test logger for RunModeProvisioningContextProvider.
    /// </summary>
    public static ILogger<RunModeProvisioningContextProvider> CreateLogger()
    {
        return NullLogger<RunModeProvisioningContextProvider>.Instance;
    }

    /// <summary>
    /// Creates a test logger for the specified type.
    /// </summary>
    public static ILogger<T> CreateLogger<T>() where T : class
    {
        return NullLogger<T>.Instance;
    }
}

/// <summary>
/// Test implementation of <see cref="TokenCredential"/>.
/// </summary>
internal sealed class TestTokenCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = CreateTestJwtToken();
        return new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = CreateTestJwtToken();
        return ValueTask.FromResult(new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1)));
    }

    private static string CreateTestJwtToken()
    {
        var headerJson = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT" });
        var headerBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(headerJson))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        var payload = new
        {
            oid = "11111111-2222-3333-4444-555555555555",
            upn = "test@example.com",
            exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            iat = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        var payloadJson = JsonSerializer.Serialize(payload);
        var payloadBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        var signatureBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-signature"))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return $"{headerBase64}.{payloadBase64}.{signatureBase64}";
    }
}

/// <summary>
/// Test implementation of <see cref="IArmClient"/>.
/// </summary>
internal sealed class TestArmClient : IArmClient
{
    private readonly Dictionary<string, object>? _deploymentOutputs;
    private readonly Func<string, Dictionary<string, object>>? _deploymentOutputsProvider;
    private readonly TestResourceGroupResource? _resourceGroup;
    private readonly ISubscriptionResource? _subscription;
    private readonly ITenantResource? _tenant;
    private readonly HashSet<string>? _existingResourceIds;
    private readonly List<string>? _deletedResourceIds;
    private readonly List<(string ResourceId, string Location)>? _purgedDeletedKeyVaults;
    private readonly IEnumerable<string>? _deploymentTargetResourceIds;
    private readonly IReadOnlyList<AzureDeploymentOperationDetails>? _deploymentOperations;
    private readonly IReadOnlyDictionary<string, IEnumerable<string>>? _supportedLocationsByResourceType;
    private readonly Func<string, string, CancellationToken, Task<IEnumerable<string>>>? _supportedLocationsProvider;
    private readonly List<string>? _canceledDeploymentIds;
    private readonly Exception? _purgeDeletedKeyVaultException;
    private readonly bool _purgeDeletedKeyVaultResult = true;
    private readonly bool _resourceGroupLookupReturnsNotFound;

    public TestRoleAssignmentCollection RoleAssignments { get; } = new();

    public Dictionary<string, string> UserAssignedIdentityPrincipalIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ResourceIdentifier? LastRoleAssignmentsScope { get; private set; }
    public Queue<object?> DeploymentProbeResults { get; } = new();
    public Queue<AzureDeploymentState?> DeploymentStates { get; } = new();
    public Exception? GetDeploymentException { get; set; }
    public int SupportedLocationsCallCount { get; private set; }
    public int GetDeploymentCallCount { get; private set; }
    public int DeploymentOperationsCallCount { get; private set; }

    public TestArmClient(Dictionary<string, object> deploymentOutputs, TestResourceGroupResource? resourceGroup = null, bool resourceGroupLookupReturnsNotFound = false)
    {
        _deploymentOutputs = deploymentOutputs;
        _resourceGroup = resourceGroup;
        _resourceGroupLookupReturnsNotFound = resourceGroupLookupReturnsNotFound;
    }

    public TestArmClient(Func<string, Dictionary<string, object>> deploymentOutputsProvider)
    {
        _deploymentOutputsProvider = deploymentOutputsProvider;
    }

    public TestArmClient(ISubscriptionResource subscription, ITenantResource? tenant = null)
    {
        _deploymentOutputs = [];
        _subscription = subscription;
        _tenant = tenant;
    }

    public TestArmClient(
        IReadOnlyList<AzureDeploymentOperationDetails> deploymentOperations,
        IReadOnlyDictionary<string, IEnumerable<string>>? supportedLocationsByResourceType = null,
        Func<string, string, CancellationToken, Task<IEnumerable<string>>>? supportedLocationsProvider = null)
        : this(new Dictionary<string, object>())
    {
        _deploymentOperations = deploymentOperations;
        _supportedLocationsByResourceType = supportedLocationsByResourceType;
        _supportedLocationsProvider = supportedLocationsProvider;
    }

    public TestArmClient(
        IEnumerable<string> existingResourceIds,
        List<string>? deletedResourceIds = null,
        IEnumerable<string>? deploymentTargetResourceIds = null,
        List<string>? canceledDeploymentIds = null,
        List<(string ResourceId, string Location)>? purgedDeletedKeyVaults = null,
        Exception? purgeDeletedKeyVaultException = null,
        bool purgeDeletedKeyVaultResult = true)
    {
        _existingResourceIds = new HashSet<string>(existingResourceIds, StringComparer.OrdinalIgnoreCase);
        _deletedResourceIds = deletedResourceIds;
        _purgedDeletedKeyVaults = purgedDeletedKeyVaults;
        _deploymentTargetResourceIds = deploymentTargetResourceIds;
        _canceledDeploymentIds = canceledDeploymentIds;
        _purgeDeletedKeyVaultException = purgeDeletedKeyVaultException;
        _purgeDeletedKeyVaultResult = purgeDeletedKeyVaultResult;
    }

    public TestArmClient() : this(new Dictionary<string, object>())
    {
    }

    public Task<(ISubscriptionResource subscription, ITenantResource tenant)> GetSubscriptionAndTenantAsync(CancellationToken cancellationToken = default)
    {
        ISubscriptionResource subscription;
        if (_subscription is not null)
        {
            subscription = _subscription;
        }
        else if (_deploymentOutputsProvider is not null)
        {
            subscription = new TestSubscriptionResource(_deploymentOutputsProvider);
        }
        else
        {
            subscription = new TestSubscriptionResource(_deploymentOutputs!, _resourceGroup, resourceGroupLookupReturnsNotFound: _resourceGroupLookupReturnsNotFound);
        }
        var tenant = _tenant ?? new TestTenantResource();
        return Task.FromResult<(ISubscriptionResource, ITenantResource)>((subscription, tenant));
    }

    public Task<IEnumerable<ITenantResource>> GetAvailableTenantsAsync(CancellationToken cancellationToken = default)
    {
        var tenants = new List<ITenantResource>
        {
            new TestTenantResource()
        };
        return Task.FromResult<IEnumerable<ITenantResource>>(tenants);
    }

    public Task<IEnumerable<ISubscriptionResource>> GetAvailableSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<ISubscriptionResource>
        {
            new TestSubscriptionResource()
        };
        return Task.FromResult<IEnumerable<ISubscriptionResource>>(subscriptions);
    }

    public Task<IEnumerable<ISubscriptionResource>> GetAvailableSubscriptionsAsync(string? tenantId, CancellationToken cancellationToken = default)
    {
        // For testing, return the same subscription regardless of tenant filtering
        _ = tenantId; // Suppress unused parameter warning
        _ = cancellationToken; // Suppress unused parameter warning
        var subscriptions = new List<ISubscriptionResource>
        {
            new TestSubscriptionResource()
        };
        return Task.FromResult<IEnumerable<ISubscriptionResource>>(subscriptions);
    }

    public Task<ISubscriptionResource> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        ISubscriptionResource subscription;
        if (_subscription is not null)
        {
            subscription = _subscription;
        }
        else if (_deploymentOutputsProvider is not null)
        {
            subscription = new TestSubscriptionResource(_deploymentOutputsProvider, subscriptionId);
        }
        else
        {
            subscription = new TestSubscriptionResource(_deploymentOutputs!, _resourceGroup, subscriptionId);
        }

        return Task.FromResult(subscription);
    }

    public Task<IEnumerable<(string Name, string DisplayName)>> GetAvailableLocationsAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        var locations = new List<(string Name, string DisplayName)>
        {
            ("eastus", "East US"),
            ("westus", "West US"),
            ("westus2", "West US 2"),
            ("westus3", "West US 3")
        };
        return Task.FromResult<IEnumerable<(string, string)>>(locations);
    }

    public Task<IEnumerable<(string Name, string Location)>> GetAvailableResourceGroupsWithLocationAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        var resourceGroups = new List<(string Name, string Location)>
        {
            ("rg-test-1", "eastus"),
            ("rg-test-2", "westus"),
            ("rg-aspire-dev", "westus2")
        };
        return Task.FromResult<IEnumerable<(string, string)>>(resourceGroups);
    }

    public async Task<IEnumerable<string>> GetSupportedLocationsAsync(string subscriptionId, string resourceType, CancellationToken cancellationToken = default)
    {
        SupportedLocationsCallCount++;

        if (_supportedLocationsProvider is not null)
        {
            return await _supportedLocationsProvider(subscriptionId, resourceType, cancellationToken).ConfigureAwait(false);
        }

        return _supportedLocationsByResourceType?.TryGetValue(resourceType, out var locations) == true
            ? locations
            : [];
    }

    public IRoleAssignmentCollection GetRoleAssignments(ResourceIdentifier scope)
    {
        LastRoleAssignmentsScope = scope;
        return RoleAssignments;
    }

    public Task<string?> GetUserAssignedIdentityPrincipalIdAsync(string identityResourceId, CancellationToken cancellationToken = default)
        => Task.FromResult(UserAssignedIdentityPrincipalIds.TryGetValue(identityResourceId, out var principalId) ? principalId : null);

    public Task<bool> ResourceExistsAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        var exists = _existingResourceIds is null || _existingResourceIds.Contains(resourceId);
        return Task.FromResult(exists);
    }

    public Task DeleteResourceAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        _existingResourceIds?.Remove(resourceId);
        _deletedResourceIds?.Add(resourceId);
        return Task.CompletedTask;
    }

    public Task<bool> PurgeDeletedKeyVaultAsync(string resourceId, string location, CancellationToken cancellationToken = default)
    {
        _purgedDeletedKeyVaults?.Add((resourceId, location));
        if (_purgeDeletedKeyVaultException is not null)
        {
            return Task.FromException<bool>(_purgeDeletedKeyVaultException);
        }

        return Task.FromResult(_purgeDeletedKeyVaultResult);
    }

    public Task CancelDeploymentAsync(string deploymentId, CancellationToken cancellationToken = default)
    {
        _canceledDeploymentIds?.Add(deploymentId);
        return Task.CompletedTask;
    }

    public Task<AzureDeploymentState?> GetDeploymentAsync(string deploymentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GetDeploymentCallCount++;

        if (GetDeploymentException is not null)
        {
            return Task.FromException<AzureDeploymentState?>(GetDeploymentException);
        }

        if (DeploymentProbeResults.Count > 0)
        {
            var result = DeploymentProbeResults.Count == 1 ? DeploymentProbeResults.Peek() : DeploymentProbeResults.Dequeue();
            return result switch
            {
                Exception ex => Task.FromException<AzureDeploymentState?>(ex),
                AzureDeploymentState deployment => Task.FromResult<AzureDeploymentState?>(deployment),
                null => Task.FromResult<AzureDeploymentState?>(null),
                _ => throw new InvalidOperationException($"Unexpected deployment probe result type '{result.GetType()}'.")
            };
        }

        if (DeploymentStates.Count > 0)
        {
            var deployment = DeploymentStates.Count == 1 ? DeploymentStates.Peek() : DeploymentStates.Dequeue();
            return Task.FromResult(deployment);
        }

        return Task.FromResult<AzureDeploymentState?>(new(
            AzureDeploymentOperationDetails.SucceededState,
            CreateDeploymentOutputs(deploymentId)));
    }

    public async IAsyncEnumerable<string> GetDeploymentTargetResourceIdsAsync(string deploymentId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _ = deploymentId;
        await Task.CompletedTask;

        if (_deploymentTargetResourceIds is null)
        {
            yield break;
        }

        foreach (var resourceId in _deploymentTargetResourceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return resourceId;
        }
    }

    public async IAsyncEnumerable<AzureDeploymentOperationDetails> GetDeploymentOperationsAsync(
        string deploymentId,
        bool recursive = true,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        DeploymentOperationsCallCount++;
        await Task.CompletedTask;

        if (_deploymentOperations is null)
        {
            yield break;
        }

        foreach (var operation in _deploymentOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return operation;
        }
    }

    private JsonObject? CreateDeploymentOutputs(string deploymentId)
    {
        Dictionary<string, object>? data;
        if (_deploymentOutputsProvider is not null)
        {
            var deploymentName = ResourceIdentifier.TryParse(deploymentId, out var parsedDeploymentId) && parsedDeploymentId is not null
                ? parsedDeploymentId.Name
                : deploymentId;
            data = _deploymentOutputsProvider(deploymentName);
        }
        else
        {
            data = _deploymentOutputs;
        }

        return data is null ? null : JsonSerializer.SerializeToNode(data)?.AsObject();
    }
}

/// <summary>
/// Test implementation of <see cref="ISubscriptionResource"/>.
/// </summary>
internal sealed class TestSubscriptionResource : ISubscriptionResource
{
    private const string DefaultSubscriptionId = "12345678-1234-1234-1234-123456789012";

    public TestSubscriptionResource(Dictionary<string, object> deploymentOutputs, TestResourceGroupResource? resourceGroup = null, string subscriptionId = DefaultSubscriptionId, bool resourceGroupLookupReturnsNotFound = false)
    {
        Id = new ResourceIdentifier($"/subscriptions/{subscriptionId}");
        Deployments = new TestArmDeploymentCollection(deploymentOutputs, deploymentName => new ResourceIdentifier($"{Id}/providers/Microsoft.Resources/deployments/{deploymentName}"));
        ResourceGroups = new TestResourceGroupCollection(deploymentOutputs, resourceGroup, resourceGroupLookupReturnsNotFound);
    }

    public TestSubscriptionResource(Dictionary<string, object> deploymentOutputs, TestResourceGroupResource? resourceGroup, bool resourceGroupLookupReturnsNotFound)
        : this(deploymentOutputs, resourceGroup, DefaultSubscriptionId, resourceGroupLookupReturnsNotFound)
    {
    }

    public TestSubscriptionResource(Func<string, Dictionary<string, object>> deploymentOutputsProvider, string subscriptionId = DefaultSubscriptionId)
    {
        Id = new ResourceIdentifier($"/subscriptions/{subscriptionId}");
        Deployments = new TestArmDeploymentCollection(deploymentOutputsProvider, deploymentName => new ResourceIdentifier($"{Id}/providers/Microsoft.Resources/deployments/{deploymentName}"));
        ResourceGroups = new TestResourceGroupCollection(deploymentOutputsProvider);
    }

    public TestSubscriptionResource() : this([])
    {
    }

    public ResourceIdentifier Id { get; }
    public string? DisplayName { get; } = "Test Subscription";
    public Guid? TenantId { get; } = Guid.Parse("87654321-4321-4321-4321-210987654321");
    public TestArmDeploymentCollection Deployments { get; }
    public TestResourceGroupCollection ResourceGroups { get; }

    public IArmDeploymentCollection GetArmDeployments()
    {
        return Deployments;
    }

    public IResourceGroupCollection GetResourceGroups()
    {
        return ResourceGroups;
    }
}

/// <summary>
/// Test implementation of <see cref="IResourceGroupCollection"/>.
/// </summary>
internal sealed class TestResourceGroupCollection : IResourceGroupCollection
{
    private readonly Dictionary<string, object>? _deploymentOutputs;
    private readonly Func<string, Dictionary<string, object>>? _deploymentOutputsProvider;
    private readonly TestResourceGroupResource? _resourceGroup;
    public string? LastRequestedResourceGroupName { get; private set; }
    public int CreateOrUpdateCallCount { get; private set; }
    public Action? OnCreateOrUpdate { get; set; }
    private readonly bool _resourceGroupLookupReturnsNotFound;

    public TestResourceGroupCollection(Dictionary<string, object> deploymentOutputs, TestResourceGroupResource? resourceGroup = null, bool resourceGroupLookupReturnsNotFound = false)
    {
        _deploymentOutputs = deploymentOutputs;
        _resourceGroup = resourceGroup;
        _resourceGroupLookupReturnsNotFound = resourceGroupLookupReturnsNotFound;
    }

    public TestResourceGroupCollection(Func<string, Dictionary<string, object>> deploymentOutputsProvider)
    {
        _deploymentOutputsProvider = deploymentOutputsProvider;
    }

    public TestResourceGroupCollection() : this([])
    {
    }

    public Task<Response<IResourceGroupResource>> GetAsync(string resourceGroupName, CancellationToken cancellationToken = default)
    {
        LastRequestedResourceGroupName = resourceGroupName;
        if (_resourceGroupLookupReturnsNotFound)
        {
            throw new RequestFailedException(404, $"Resource group '{resourceGroupName}' was not found.");
        }

        if (_resourceGroup is not null)
        {
            return Task.FromResult(Response.FromValue<IResourceGroupResource>(_resourceGroup, new MockResponse(200)));
        }

        IResourceGroupResource resourceGroup;
        if (_deploymentOutputsProvider is not null)
        {
            resourceGroup = new TestResourceGroupResource(resourceGroupName, _deploymentOutputsProvider);
        }
        else
        {
            resourceGroup = new TestResourceGroupResource(resourceGroupName, _deploymentOutputs!);
        }
        return Task.FromResult(Response.FromValue<IResourceGroupResource>(resourceGroup, new MockResponse(200)));
    }

    public Task<ArmOperation<IResourceGroupResource>> CreateOrUpdateAsync(WaitUntil waitUntil, string resourceGroupName, ResourceGroupData data, CancellationToken cancellationToken = default)
    {
        CreateOrUpdateCallCount++;
        OnCreateOrUpdate?.Invoke();
        IResourceGroupResource resourceGroup;
        if (_deploymentOutputsProvider is not null)
        {
            resourceGroup = new TestResourceGroupResource(resourceGroupName, _deploymentOutputsProvider);
        }
        else
        {
            resourceGroup = new TestResourceGroupResource(resourceGroupName, _deploymentOutputs!);
        }
        var operation = new TestArmOperation<IResourceGroupResource>(resourceGroup);
        return Task.FromResult<ArmOperation<IResourceGroupResource>>(operation);
    }
}

/// <summary>
/// Test implementation of <see cref="IResourceGroupResource"/>.
/// </summary>
internal sealed class TestResourceGroupResource : IResourceGroupResource
{
    private const string DefaultSubscriptionId = "12345678-1234-1234-1234-123456789012";
    private readonly string _name;
    private readonly RequestFailedException? _deleteException;
    private readonly Func<CancellationToken, Task>? _deleteCallback;

    public TestResourceGroupResource(string name, Dictionary<string, object> deploymentOutputs, string subscriptionId = DefaultSubscriptionId)
    {
        _name = name;
        Id = new ResourceIdentifier($"/subscriptions/{subscriptionId}/resourceGroups/{name}");
        Deployments = new TestArmDeploymentCollection(deploymentOutputs, deploymentName => new ResourceIdentifier($"{Id}/providers/Microsoft.Resources/deployments/{deploymentName}"));
    }

    public TestResourceGroupResource(string name, Func<string, Dictionary<string, object>> deploymentOutputsProvider, string subscriptionId = DefaultSubscriptionId)
    {
        _name = name;
        Id = new ResourceIdentifier($"/subscriptions/{subscriptionId}/resourceGroups/{name}");
        Deployments = new TestArmDeploymentCollection(deploymentOutputsProvider, deploymentName => new ResourceIdentifier($"{Id}/providers/Microsoft.Resources/deployments/{deploymentName}"));
    }

    public TestResourceGroupResource(string name = "test-rg") : this(name, [])
    {
    }

    public TestResourceGroupResource(string name, RequestFailedException deleteException)
        : this(name)
    {
        _deleteException = deleteException;
    }

    public TestResourceGroupResource(string name, Func<CancellationToken, Task> deleteCallback)
        : this(name)
    {
        _deleteCallback = deleteCallback;
    }

    public int DeleteCallCount { get; private set; }

    public ResourceIdentifier Id { get; }
    public string Name => _name;
    public TestArmDeploymentCollection Deployments { get; }

    public IArmDeploymentCollection GetArmDeployments()
    {
        return Deployments;
    }

    public bool WasDeleteCalled { get; private set; }
    public bool WasGetResourcesCalled { get; private set; }

    public async Task<ArmOperation> DeleteAsync(WaitUntil waitUntil, CancellationToken cancellationToken = default)
    {
        WasDeleteCalled = true;
        DeleteCallCount++;
        if (_deleteException is not null)
        {
            throw _deleteException;
        }

        if (_deleteCallback is not null)
        {
            await _deleteCallback(cancellationToken).ConfigureAwait(false);
        }

        return new TestDeleteArmOperation();
    }

    public async IAsyncEnumerable<(string Name, string ResourceType)> GetResourcesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        WasGetResourcesCalled = true;
        await Task.CompletedTask;
        yield break;
    }
}

/// <summary>
/// Test implementation of <see cref="IRoleAssignmentCollection"/>.
/// </summary>
internal sealed class TestRoleAssignmentCollection : IRoleAssignmentCollection
{
    public bool WasCreateOrUpdateCalled { get; private set; }
    public WaitUntil? WaitUntil { get; private set; }
    public string? RoleAssignmentName { get; private set; }
    public RoleAssignmentCreateOrUpdateContent? Content { get; private set; }
    public CancellationToken CancellationToken { get; private set; }

    public Task<ArmOperation<RoleAssignmentResource>> CreateOrUpdateAsync(
        WaitUntil waitUntil,
        string roleAssignmentName,
        RoleAssignmentCreateOrUpdateContent content,
        CancellationToken cancellationToken = default)
    {
        WasCreateOrUpdateCalled = true;
        WaitUntil = waitUntil;
        RoleAssignmentName = roleAssignmentName;
        Content = content;
        CancellationToken = cancellationToken;

        return Task.FromResult<ArmOperation<RoleAssignmentResource>>(new TestArmOperation<RoleAssignmentResource>(default!));
    }

    /// <summary>
    /// Role assignments returned by <see cref="GetAllAsync"/> when <see cref="GetAllAsyncResultsFactory"/> is not set.
    /// </summary>
    public List<RoleAssignmentData> AssignmentsToReturn { get; } = [];

    /// <summary>
    /// Optional per-call override, keyed by the 1-based call number, used to simulate role assignments
    /// only becoming visible after a number of polling attempts.
    /// </summary>
    public Func<int, IEnumerable<RoleAssignmentData>>? GetAllAsyncResultsFactory { get; set; }

    public int GetAllAsyncCallCount { get; private set; }

    public string? LastFilter { get; private set; }

    public async IAsyncEnumerable<RoleAssignmentResource> GetAllAsync(
        string? filter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        GetAllAsyncCallCount++;
        LastFilter = filter;

        // Yield so the method genuinely runs asynchronously, matching the real SDK's paged behavior.
        await Task.Yield();

        var results = GetAllAsyncResultsFactory?.Invoke(GetAllAsyncCallCount) ?? AssignmentsToReturn;

        foreach (var data in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new TestRoleAssignmentResource(data);
        }
    }
}

/// <summary>
/// Test double for <see cref="RoleAssignmentResource"/> that returns preset data without requiring a
/// real <see cref="ArmClient"/> backing it. The SDK exposes a virtual <c>Data</c> getter specifically to
/// support this kind of mocking.
/// </summary>
internal sealed class TestRoleAssignmentResource(RoleAssignmentData data) : RoleAssignmentResource
{
    public override RoleAssignmentData Data => data;

    public override bool HasData => true;
}

/// <summary>
/// Test implementation of <see cref="IArmDeploymentCollection"/>.
/// </summary>
internal sealed class TestArmDeploymentCollection : IArmDeploymentCollection
{
    private readonly Dictionary<string, object>? _deploymentOutputs;
    private readonly Func<string, Dictionary<string, object>>? _deploymentOutputsProvider;
    private readonly Func<string, ResourceIdentifier>? _deploymentIdFactory;

    public TestArmDeploymentCollection(Dictionary<string, object> deploymentOutputs, Func<string, ResourceIdentifier>? deploymentIdFactory = null)
    {
        _deploymentOutputs = deploymentOutputs;
        _deploymentIdFactory = deploymentIdFactory;
    }

    public TestArmDeploymentCollection(Func<string, Dictionary<string, object>> deploymentOutputsProvider, Func<string, ResourceIdentifier>? deploymentIdFactory = null)
    {
        _deploymentOutputsProvider = deploymentOutputsProvider;
        _deploymentIdFactory = deploymentIdFactory;
    }

    public TestArmDeploymentCollection() : this([])
    {
    }

    public Task<ArmOperation<ArmDeploymentResource>> CreateOrUpdateAsync(
        WaitUntil waitUntil,
        string deploymentName,
        ArmDeploymentContent content,
        CancellationToken cancellationToken = default)
    {
        WasCreateOrUpdateCalled = true;
        WaitUntil = waitUntil;
        DeploymentName = deploymentName;
        Content = content;
        CancellationToken = cancellationToken;

        var deploymentId = _deploymentIdFactory?.Invoke(deploymentName);
        TestArmDeploymentResource deployment;
        if (_deploymentOutputsProvider is not null)
        {
            deployment = new TestArmDeploymentResource(deploymentName, _deploymentOutputsProvider, deploymentId);
        }
        else
        {
            deployment = new TestArmDeploymentResource(deploymentName, _deploymentOutputs!, deploymentId);
        }
        var operation = new TestArmOperation<ArmDeploymentResource>(deployment);
        return Task.FromResult<ArmOperation<ArmDeploymentResource>>(operation);
    }

    public bool WasCreateOrUpdateCalled { get; private set; }
    public WaitUntil? WaitUntil { get; private set; }
    public string? DeploymentName { get; private set; }
    public ArmDeploymentContent? Content { get; private set; }
    public CancellationToken CancellationToken { get; private set; }

    public Task CancelAsync(string deploymentName, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// Test implementation of <see cref="ITenantResource"/>.
/// </summary>
internal sealed class TestTenantResource : ITenantResource
{
    public TestTenantResource(Dictionary<string, object> deploymentOutputs)
    {
        Deployments = new TestArmDeploymentCollection(deploymentOutputs, deploymentName => new ResourceIdentifier($"/providers/Microsoft.Resources/deployments/{deploymentName}"));
    }

    public TestTenantResource(Func<string, Dictionary<string, object>> deploymentOutputsProvider)
    {
        Deployments = new TestArmDeploymentCollection(deploymentOutputsProvider, deploymentName => new ResourceIdentifier($"/providers/Microsoft.Resources/deployments/{deploymentName}"));
    }

    public TestTenantResource() : this([])
    {
    }

    public Guid? TenantId { get; } = Guid.Parse("87654321-4321-4321-4321-210987654321");
    public string? DisplayName { get; } = "Test Tenant";
    public string? DefaultDomain { get; } = "testdomain.onmicrosoft.com";
    public TestArmDeploymentCollection Deployments { get; }

    public IArmDeploymentCollection GetArmDeployments()
    {
        return Deployments;
    }
}

/// <summary>
/// Test implementation of ArmOperation for testing.
/// </summary>
internal sealed class TestArmOperation<T>(T value) : ArmOperation<T>
{
    public override string Id { get; } = Guid.NewGuid().ToString();
    public override T Value { get; } = value;
    public override bool HasCompleted { get; } = true;
    public override bool HasValue { get; } = true;

    public override Response GetRawResponse() => new MockResponse(200);
    public override Response UpdateStatus(CancellationToken cancellationToken = default) => new MockResponse(200);
    public override ValueTask<Response> UpdateStatusAsync(CancellationToken cancellationToken = default) => new ValueTask<Response>(new MockResponse(200));
    public override ValueTask<Response<T>> WaitForCompletionAsync(CancellationToken cancellationToken = default) => new ValueTask<Response<T>>(Response.FromValue(Value, new MockResponse(200)));
    public override ValueTask<Response<T>> WaitForCompletionAsync(TimeSpan pollingInterval, CancellationToken cancellationToken = default) => new ValueTask<Response<T>>(Response.FromValue(Value, new MockResponse(200)));
    public override Response<T> WaitForCompletion(CancellationToken cancellationToken = default) => Response.FromValue(Value, new MockResponse(200));
    public override Response<T> WaitForCompletion(TimeSpan pollingInterval, CancellationToken cancellationToken = default) => Response.FromValue(Value, new MockResponse(200));
}

internal sealed class TestDeleteArmOperation : ArmOperation
{
    public override string Id { get; } = Guid.NewGuid().ToString();
    public override bool HasCompleted { get; } = true;

    public override Response GetRawResponse() => new MockResponse(200);
    public override Response UpdateStatus(CancellationToken cancellationToken = default) => new MockResponse(200);
    public override ValueTask<Response> UpdateStatusAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Response>(new MockResponse(200));
    public override ValueTask<Response> WaitForCompletionResponseAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Response>(new MockResponse(200));
    public override ValueTask<Response> WaitForCompletionResponseAsync(TimeSpan pollingInterval, CancellationToken cancellationToken = default) => ValueTask.FromResult<Response>(new MockResponse(200));
}

/// <summary>
/// Test implementation of ArmDeploymentResource for testing.
/// </summary>
internal sealed class TestArmDeploymentResource : ArmDeploymentResource
{
    private readonly string _name;
    private readonly Dictionary<string, object>? _deploymentData;
    private readonly Func<string, Dictionary<string, object>>? _deploymentDataProvider;
    private readonly ResourceIdentifier? _id;
    private readonly ResourcesProvisioningState _provisioningState;

    public TestArmDeploymentResource(string name, Dictionary<string, object> deploymentData, ResourceIdentifier? id = null, ResourcesProvisioningState? provisioningState = null)
    {
        _name = name;
        _deploymentData = deploymentData;
        _id = id;
        _provisioningState = provisioningState ?? ResourcesProvisioningState.Succeeded;
    }

    public TestArmDeploymentResource(string name, Dictionary<string, object> deploymentData, ResourcesProvisioningState provisioningState)
        : this(name, deploymentData, id: null, provisioningState)
    {
    }

    public TestArmDeploymentResource(string name, Func<string, Dictionary<string, object>> deploymentDataProvider, ResourceIdentifier? id = null, ResourcesProvisioningState? provisioningState = null)
    {
        _name = name;
        _deploymentDataProvider = deploymentDataProvider;
        _id = id;
        _provisioningState = provisioningState ?? ResourcesProvisioningState.Succeeded;
    }

    public TestArmDeploymentResource(string name, Func<string, Dictionary<string, object>> deploymentDataProvider, ResourcesProvisioningState provisioningState)
        : this(name, deploymentDataProvider, id: null, provisioningState)
    {
    }

    public override ResourceIdentifier Id => _id ?? new ResourceIdentifier($"/subscriptions/12345678-1234-1234-1234-123456789012/resourceGroups/test-rg/providers/Microsoft.Resources/deployments/{_name}");

    public override ArmDeploymentData Data
    {
        get
        {
            Dictionary<string, object> data;
            if (_deploymentDataProvider is not null)
            {
                data = _deploymentDataProvider(_name);
            }
            else
            {
                data = _deploymentData!;
            }
            return ArmResourcesModelFactory.ArmDeploymentData(Id, _name, properties: ArmResourcesModelFactory.ArmDeploymentPropertiesExtended(provisioningState: _provisioningState, outputs: BinaryData.FromObjectAsJson(data)));
        }
    }

    public override bool HasData => true;
}

/// <summary>
/// Mock Response implementation for testing.
/// </summary>
internal sealed class MockResponse(int status) : Response
{
    public override int Status { get; } = status;
    public override string ReasonPhrase { get; } = "OK";
    public override Stream? ContentStream { get; set; }
    public override string ClientRequestId { get; set; } = Guid.NewGuid().ToString();

    protected override bool ContainsHeader(string name) => false;
    protected override IEnumerable<HttpHeader> EnumerateHeaders() => Enumerable.Empty<HttpHeader>();
    protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
    {
        value = default;
        return false;
    }
    protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
    {
        values = default;
        return false;
    }
    public override void Dispose() { }
}

internal sealed class TestArmClientProvider : IArmClientProvider
{
    private readonly IArmClient? _armClient;
    private readonly Dictionary<string, object>? _deploymentOutputs;
    private readonly Func<string, Dictionary<string, object>>? _deploymentOutputsProvider;
    private readonly TestResourceGroupResource? _resourceGroup;
    private readonly IEnumerable<string>? _existingResourceIds;
    private readonly List<string>? _deletedResourceIds;
    private readonly List<(string ResourceId, string Location)>? _purgedDeletedKeyVaults;
    private readonly IEnumerable<string>? _deploymentTargetResourceIds;
    private readonly List<string>? _canceledDeploymentIds;
    private readonly Exception? _purgeDeletedKeyVaultException;
    private readonly bool _purgeDeletedKeyVaultResult = true;
    private readonly bool _resourceGroupLookupReturnsNotFound;

    public TestArmClientProvider(Dictionary<string, object> deploymentOutputs)
    {
        _deploymentOutputs = deploymentOutputs;
    }

    public TestArmClientProvider(IArmClient armClient)
    {
        _armClient = armClient;
    }

    public TestArmClientProvider(Func<string, Dictionary<string, object>> deploymentOutputsProvider)
    {
        _deploymentOutputsProvider = deploymentOutputsProvider;
    }

    public TestArmClientProvider(TestResourceGroupResource resourceGroup)
    {
        _resourceGroup = resourceGroup;
        _deploymentOutputs = [];
    }

    public TestArmClientProvider(bool resourceGroupLookupReturnsNotFound)
    {
        _resourceGroupLookupReturnsNotFound = resourceGroupLookupReturnsNotFound;
        _deploymentOutputs = [];
    }

    public TestArmClientProvider(
        IEnumerable<string> existingResourceIds,
        List<string>? deletedResourceIds = null,
        IEnumerable<string>? deploymentTargetResourceIds = null,
        List<string>? canceledDeploymentIds = null,
        List<(string ResourceId, string Location)>? purgedDeletedKeyVaults = null,
        Exception? purgeDeletedKeyVaultException = null,
        bool purgeDeletedKeyVaultResult = true)
    {
        _existingResourceIds = existingResourceIds;
        _deletedResourceIds = deletedResourceIds;
        _purgedDeletedKeyVaults = purgedDeletedKeyVaults;
        _deploymentTargetResourceIds = deploymentTargetResourceIds;
        _canceledDeploymentIds = canceledDeploymentIds;
        _purgeDeletedKeyVaultException = purgeDeletedKeyVaultException;
        _purgeDeletedKeyVaultResult = purgeDeletedKeyVaultResult;
    }

    public TestArmClientProvider() : this(new Dictionary<string, object>())
    {
    }

    public IArmClient GetArmClient(TokenCredential credential, string subscriptionId)
    {
        if (_armClient is not null)
        {
            return _armClient;
        }
        if (_deploymentOutputsProvider is not null)
        {
            return new TestArmClient(_deploymentOutputsProvider);
        }
        if (_existingResourceIds is not null)
        {
            return new TestArmClient(_existingResourceIds, _deletedResourceIds, _deploymentTargetResourceIds, _canceledDeploymentIds, _purgedDeletedKeyVaults, _purgeDeletedKeyVaultException, _purgeDeletedKeyVaultResult);
        }
        return new TestArmClient(_deploymentOutputs!, _resourceGroup, _resourceGroupLookupReturnsNotFound);
    }

    public IArmClient GetArmClient(TokenCredential credential)
    {
        return new TestArmClient();
    }
}

internal sealed class TestSecretClientProvider(ITokenCredentialProvider tokenCredentialProvider) : ISecretClientProvider
{
    public SecretClient GetSecretClient(Uri vaultUri)
    {
        var credential = tokenCredentialProvider.TokenCredential;
        return new SecretClient(vaultUri, credential);
    }
}

/// <summary>
/// Test implementation of <see cref="IHostEnvironment"/>.
/// </summary>
internal sealed class TestHostEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Test";
    public string ApplicationName { get; set; } = "TestApp";
    public string ContentRootPath { get; set; } = "/test";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed class TestBicepCompiler : IBicepCompiler
{
    public Task<string> CompileBicepToArmAsync(string bicepFilePath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(@"{
  ""$schema"": ""https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"",
  ""contentVersion"": ""1.0.0.0"",
  ""parameters"": {},
  ""resources"": []
}");
    }
}

internal sealed class TestUserSecretsManager : IDeploymentStateManager
{
    private readonly JsonObject _state = [];

    public string? StateFilePath => null;

    public Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, CancellationToken cancellationToken = default)
    {
        var sectionData = _state.TryGetPropertyValue(sectionName, out var node) && node is JsonObject obj
            ? obj
            : new JsonObject();
        return Task.FromResult(new DeploymentStateSection(sectionName, sectionData, 0));
    }

    public Task<DeploymentStateSection> AcquireCurrentSectionAsync(string sectionName, CancellationToken cancellationToken = default)
        => AcquireSectionAsync(sectionName, cancellationToken);

    public Task DeleteSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task SaveSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        _state[section.SectionName] = section.Data;
        return Task.CompletedTask;
    }

    public Task ClearAllStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class TestAzurePrincipalProvider : IAzurePrincipalProvider
{
    public Task<AzurePrincipal> GetPrincipalAsync(CancellationToken cancellationToken = default)
    {
        var principal = new AzurePrincipal(Guid.Parse("11111111-2222-3333-4444-555555555555"), "test@example.com");
        return Task.FromResult(principal);
    }
}

internal sealed class TestTokenCredentialProvider(TokenCredential? credential = null) : ITokenCredentialProvider
{
    public TokenCredential TokenCredential { get; } = credential ?? new TestTokenCredential();
}

/// <summary>
/// Mock implementation of IProcessRunner for testing that captures executed commands.
/// </summary>
internal sealed class MockProcessRunner : IProcessRunner
{
    /// <summary>
    /// Gets the list of commands that were executed.
    /// </summary>
    public List<ExecutedCommand> ExecutedCommands { get; } = [];

    /// <summary>
    /// Gets or sets the configured results for specific commands.
    /// Key format: "{executablePath} {arguments}"
    /// </summary>
    public Dictionary<string, ProcessResult> CommandResults { get; set; } = [];

    /// <summary>
    /// Gets or sets the default process result to return when no specific result is configured.
    /// </summary>
    public ProcessResult DefaultResult { get; set; } = new(0);

    /// <summary>
    /// Represents a command that was executed.
    /// </summary>
    public sealed record ExecutedCommand(string ExecutablePath, string? Arguments, string? WorkingDirectory);

    public (Task<ProcessResult>, IAsyncDisposable) Run(ProcessSpec processSpec)
    {
        // Capture the executed command
        var executedCommand = new ExecutedCommand(processSpec.ExecutablePath, processSpec.Arguments, processSpec.WorkingDirectory);
        ExecutedCommands.Add(executedCommand);

        // Determine the result to return
        var commandKey = $"{processSpec.ExecutablePath} {processSpec.Arguments ?? ""}".Trim();
        var result = CommandResults.TryGetValue(commandKey, out var configuredResult) ? configuredResult : DefaultResult;

        // Create a task that completes immediately with the configured result
        var resultTask = Task.FromResult(result);

        // Create a no-op disposable
        var disposable = new NoOpAsyncDisposable();

        return (resultTask, disposable);
    }

    private sealed class NoOpAsyncDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
