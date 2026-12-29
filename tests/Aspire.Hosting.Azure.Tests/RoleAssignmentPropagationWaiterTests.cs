// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Azure.Provisioning;
using Aspire.Hosting.Azure.Provisioning.Internal;
using Aspire.Hosting.Utils;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.ContainerRegistry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Azure.Tests;

public class RoleAssignmentPropagationWaiterTests
{
    private const string RegistryId = "/subscriptions/12345678-1234-1234-1234-123456789012/resourceGroups/test-rg/providers/Microsoft.ContainerRegistry/registries/acr";
    private const string IdentityId = "/subscriptions/12345678-1234-1234-1234-123456789012/resourceGroups/test-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/env-mi";
    private const string ManagedIdentityIdOutput = "AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID";

    private static readonly Guid s_principalId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
    private static readonly RoleDefinition s_acrPull = new(ContainerRegistryBuiltInRole.AcrPull.ToString(), "AcrPull");
    private static readonly RoleDefinition s_acrPush = new(ContainerRegistryBuiltInRole.AcrPush.ToString(), "AcrPush");

    [Fact]
    public async Task WaitAsync_ReturnsAfterOnePoll_WhenTargetedAssignmentIsVisible()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));
        var roleAssignments = CreateTargetedRoleAssignments(s_acrPull);

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(1, armClient.RoleAssignments.GetAllAsyncCallCount);
        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
        Assert.Equal(RegistryId, armClient.LastRoleAssignmentsScope?.ToString());
    }

    [Fact]
    public async Task WaitAsync_PollsUntilEveryRoleIsVisibleInTheSamePoll()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.GetAllAsyncResultsFactory = call => call < 3
            ? [ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id)]
            : [ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id), ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPush.Id)];
        var roleAssignments = CreateTargetedRoleAssignments(s_acrPull, s_acrPush);

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(3, armClient.RoleAssignments.GetAllAsyncCallCount);
    }

    [Fact]
    public async Task WaitAsync_LogsTimeoutWarningAndReturns_WhenAssignmentNeverBecomesVisible()
    {
        var armClient = new TestArmClient();
        var roleAssignments = CreateTargetedRoleAssignments(s_acrPull);
        var sink = new TestSink();
        var waiter = CreateWaiter();
        waiter.MaxAttempts = 2;

        await waiter.WaitAsync(roleAssignments, CreateContext(armClient), new TestLogger("test", sink, enabled: true), CancellationToken.None);

        Assert.Equal(2, armClient.RoleAssignments.GetAllAsyncCallCount);
        var write = Assert.Single(sink.Writes);
        Assert.Equal(LogLevel.Warning, write.LogLevel);
        Assert.Equal(
            "Timed out waiting for role assignment acr-roles to become visible to Azure RBAC after 2 attempts. Proceeding anyway; dependent resources may transiently fail to authenticate until the assignment finishes propagating.",
            write.Message);
    }

    [Fact]
    public async Task WaitAsync_SkipsCheck_WhenNoRolesAreTracked()
    {
        var armClient = new TestArmClient();
        var roleAssignments = CreateTargetedRoleAssignments();

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(0, armClient.RoleAssignments.GetAllAsyncCallCount);
    }

    [Fact]
    public async Task WaitAsync_UsesPrincipalIdParameter_ForGrantWithoutIdentityResource()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));
        var roleAssignments = CreateRoleAssignmentsWithoutIdentity(s_acrPull);
        // BicepProvisioner binds an unset principalId parameter to the deploying principal.
        roleAssignments.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = s_principalId;

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(1, armClient.RoleAssignments.GetAllAsyncCallCount);
        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
    }

    [Fact]
    public async Task WaitAsync_ResolvesOutputBackedPrincipalIdParameter()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));
        var cluster = new AzureProvisioningResource("aks", _ => { });
        cluster.Outputs["kubeletIdentityObjectId"] = s_principalId.ToString();
        var roleAssignments = CreateRoleAssignmentsWithoutIdentity(s_acrPull);
        // The existing AKS kubelet grant binds principalId to the cluster's kubelet output.
        roleAssignments.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = new BicepOutputReference("kubeletIdentityObjectId", cluster);

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
    }

    [Fact]
    public async Task WaitAsync_InvokesDeferredPrincipalIdParameter()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));
        var roleAssignments = CreateRoleAssignmentsWithoutIdentity(s_acrPull);
        roleAssignments.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = (Func<object?>)(() => s_principalId);

        await CreateWaiter().WaitAsync(roleAssignments, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
    }

    [Fact]
    public async Task WaitAsync_UsesDeployingPrincipal_WhenPrincipalIdParameterIsUnbound()
    {
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));
        var roleAssignments = CreateRoleAssignmentsWithoutIdentity(s_acrPull);
        // An adopted deployment leaves the parameter unbound; ARM received the deploying principal.
        roleAssignments.Parameters[AzureBicepResource.KnownParameters.PrincipalId] = null;
        var context = ProvisioningTestHelpers.CreateTestProvisioningContext(
            armClient: armClient,
            principal: new AzurePrincipal(s_principalId, "test@example.com"));

        await CreateWaiter().WaitAsync(roleAssignments, context, NullLogger.Instance, CancellationToken.None);

        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
    }

    [Fact]
    public async Task WaitAsync_UsesPrincipalIdOutput_WhenPullIdentityIsAPrincipalId()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var environment = builder.AddAzureContainerAppEnvironment("env").Resource;
        var registry = Assert.IsAssignableFrom<AzureBicepResource>(((IAzureComputeEnvironmentResource)environment).ContainerRegistry);
        registry.Outputs["id"] = RegistryId;
        // Foundry projects pull with their system-assigned identity and export its principal ID here.
        environment.Outputs[ManagedIdentityIdOutput] = s_principalId.ToString();
        var armClient = new TestArmClient();
        armClient.RoleAssignments.AssignmentsToReturn.Add(ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id));

        await CreateWaiter().WaitAsync(environment, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(1, armClient.RoleAssignments.GetAllAsyncCallCount);
        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
        Assert.Equal(RegistryId, armClient.LastRoleAssignmentsScope?.ToString());
    }

    [Theory]
    [InlineData("container-apps")]
    [InlineData("existing-container-apps")]
    [InlineData("container-apps-supplied-identity")]
    [InlineData("app-service")]
    [InlineData("sandboxes")]
    public async Task WaitAsync_HoldsComputeEnvironmentUntilPullIdentityCanPullFromRegistry(string environmentKind)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        AzureProvisioningResource environment = environmentKind switch
        {
            "container-apps" => builder.AddAzureContainerAppEnvironment("env").Resource,
            "existing-container-apps" => builder.AddAzureContainerAppEnvironment("env").PublishAsExisting("existing-env", "existing-rg").Resource,
            "container-apps-supplied-identity" => builder.AddAzureContainerAppEnvironment("env").WithAcrPullIdentity(builder.AddAzureUserAssignedIdentity("pull-identity")).Resource,
            "app-service" => builder.AddAzureAppServiceEnvironment("env").Resource,
            "sandboxes" => builder.AddAzureSandboxGroup("env").Resource,
            _ => throw new ArgumentOutOfRangeException(nameof(environmentKind))
        };
        var registry = Assert.IsAssignableFrom<AzureBicepResource>(((IAzureComputeEnvironmentResource)environment).ContainerRegistry);
        registry.Outputs["id"] = RegistryId;
        environment.Outputs[ManagedIdentityIdOutput] = IdentityId;

        var armClient = new TestArmClient();
        armClient.UserAssignedIdentityPrincipalIds[IdentityId] = s_principalId.ToString();
        armClient.RoleAssignments.GetAllAsyncResultsFactory = call => call < 2
            ? []
            : [ProvisioningTestHelpers.CreateRoleAssignmentData(s_principalId, s_acrPull.Id)];

        await CreateWaiter().WaitAsync(environment, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(2, armClient.RoleAssignments.GetAllAsyncCallCount);
        Assert.Equal($"principalId eq '{s_principalId:D}'", armClient.RoleAssignments.LastFilter);
        Assert.Equal(RegistryId, armClient.LastRoleAssignmentsScope?.ToString());
    }

    [Fact]
    public async Task WaitAsync_SkipsComputeEnvironment_WhenPullIdentityOutputIsMissing()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var environment = builder.AddAzureContainerAppEnvironment("env").Resource;
        var registry = Assert.IsAssignableFrom<AzureBicepResource>(((IAzureComputeEnvironmentResource)environment).ContainerRegistry);
        registry.Outputs["id"] = RegistryId;
        var armClient = new TestArmClient();

        await CreateWaiter().WaitAsync(environment, CreateContext(armClient), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(0, armClient.RoleAssignments.GetAllAsyncCallCount);
    }

    [Fact]
    public async Task RoleAssignmentResource_TracksRolesGrantedByItsModuleCallback()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddAzureContainerRegistry("acr");
        // Shaped like the existing AKS cluster's kubelet grant, whose roles only come from the module callback.
        var roleAssignments = new AzureRoleAssignmentResource(
            "kubelet-roles",
            registry.Resource,
            ownerResource: null,
            identityResource: null,
            infrastructure => registry.Resource.AddRoleAssignments(new CallbackRoleAssignmentsContext(infrastructure, [s_acrPull])));
        Assert.Empty(roleAssignments.Roles);

        await AzureManifestUtils.GetManifestWithBicep(roleAssignments, skipPreparer: true);

        Assert.Equal(s_acrPull.Id, Assert.Single(roleAssignments.Roles).Id);
    }

    private static RoleAssignmentPropagationWaiter CreateWaiter() => new(TimeProvider.System) { PollInterval = TimeSpan.Zero };

    private static ProvisioningContext CreateContext(TestArmClient armClient) =>
        ProvisioningTestHelpers.CreateTestProvisioningContext(armClient: armClient);

    private static AzureProvisioningResource CreateRegistry()
    {
        var registry = new AzureProvisioningResource("acr", _ => { });
        registry.Outputs["id"] = RegistryId;
        return registry;
    }

    private static AzureRoleAssignmentResource CreateTargetedRoleAssignments(params RoleDefinition[] roles)
    {
        var identity = new AzureUserAssignedIdentityResource("env-mi");
        identity.Outputs["principalId"] = s_principalId.ToString();

        return new AzureRoleAssignmentResource("acr-roles", CreateRegistry(), identity, identity, _ => { })
        {
            Roles = new HashSet<RoleDefinition>(roles)
        };
    }

    private static AzureRoleAssignmentResource CreateRoleAssignmentsWithoutIdentity(params RoleDefinition[] roles) =>
        new("acr-roles", CreateRegistry(), ownerResource: null, identityResource: null, _ => { })
        {
            Roles = new HashSet<RoleDefinition>(roles)
        };

    private sealed class CallbackRoleAssignmentsContext(AzureResourceInfrastructure infrastructure, IEnumerable<RoleDefinition> roles) : IAddRoleAssignmentsContext
    {
        public AzureResourceInfrastructure Infrastructure { get; } = infrastructure;

        public IEnumerable<RoleDefinition> Roles { get; } = roles;

        public BicepValue<RoleManagementPrincipalType> PrincipalType => RoleManagementPrincipalType.ServicePrincipal;

        public BicepValue<Guid> PrincipalId { get; } = new Guid("aaaaaaaa-1111-2222-3333-444444444444");

        public BicepValue<string> PrincipalName => throw new NotSupportedException();

        public DistributedApplicationExecutionContext ExecutionContext { get; } = new(DistributedApplicationOperation.Publish);
    }
}
