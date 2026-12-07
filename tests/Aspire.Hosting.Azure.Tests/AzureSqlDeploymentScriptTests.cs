// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
#pragma warning disable ASPIREAZURE003

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using static Aspire.Hosting.Utils.AzureManifestUtils;

namespace Aspire.Hosting.Azure.Tests;

public class AzureSqlDeploymentScriptTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task SqlWithPrivateEndpoint_AutoCreatesBothSubnetAndStorage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqlWithEnforcedNetworkSecurityPerimeter_DeploymentScriptWaitsForPerimeter(bool existingPerimeter)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var nsp = builder.AddNetworkSecurityPerimeter("nsp");
        if (existingPerimeter)
        {
            nsp.PublishAsExisting("existing-nsp", resourceGroup: null);
        }

        var sqlServer = builder.AddAzureSqlServer("sql")
            .WithNetworkSecurityPerimeter(nsp);
        var db = sqlServer.AddDatabase("db");

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var roles = model.Resources.OfType<AzureProvisioningResource>().Single(r => r.Name == "api-roles-sql");
        var (manifest, bicep) = await GetManifestWithBicep(roles, skipPreparer: true);

        Assert.Contains("resource nsp 'Microsoft.Network/networkSecurityPerimeters@2025-05-01' existing = {", bicep);
        Assert.Matches(@"resource script_sql_db 'Microsoft\.Resources/deploymentScripts@[^']+' = \{[\s\S]*dependsOn: \[\s*nsp\s*\]", bicep);
        Assert.Equal("{nsp.outputs.name}", manifest["params"]!["nsp_outputs_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_ExplicitSubnet_AutoCreatesStorage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");
        var aciSubnet = vnet.AddSubnet("acisubnet", "10.0.2.0/29");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);
        sqlServer.WithAdminDeploymentScriptSubnet(aciSubnet);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_ExplicitStorage_AutoCreatesSubnet()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);

        var storage = builder.AddAzureStorage("depscriptstorage");
        sqlServer.WithAdminDeploymentScriptStorage(storage);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_BothExplicitSubnetAndStorage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");
        var aciSubnet = vnet.AddSubnet("acisubnet", "10.0.2.0/29");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);
        sqlServer.WithAdminDeploymentScriptSubnet(aciSubnet);

        var storage = builder.AddAzureStorage("depscriptstorage");
        sqlServer.WithAdminDeploymentScriptStorage(storage);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_StorageBeforePrivateEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        // Call WithAdminDeploymentScriptStorage BEFORE AddPrivateEndpoint
        var storage = builder.AddAzureStorage("depscriptstorage");
        sqlServer.WithAdminDeploymentScriptStorage(storage);

        peSubnet.AddPrivateEndpoint(sqlServer);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_SubnetBeforePrivateEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");
        var aciSubnet = vnet.AddSubnet("acisubnet", "10.0.2.0/29");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        // Call WithAdminDeploymentScriptSubnet BEFORE AddPrivateEndpoint
        sqlServer.WithAdminDeploymentScriptSubnet(aciSubnet);

        peSubnet.AddPrivateEndpoint(sqlServer);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_ClearDefaultRoleAssignments_RemovesDeploymentScriptInfra()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");

        var sqlServer = builder.AddAzureSqlServer("sql")
            .ClearDefaultRoleAssignments();
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        await VerifyAllAzureBicep(builder);
    }

    [Fact]
    public async Task SqlWithPrivateEndpoint_UserDelegatedAdminScriptSubnet_KeepsSingleAciDelegation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("myvnet");
        var peSubnet = vnet.AddSubnet("pesubnet", "10.0.1.0/24");

        // The user supplies their own admin deployment-script subnet and pre-delegates it to a
        // different service. The admin deployment script requires the subnet be delegated to ACI, so
        // the delegation must be replaced (not appended). Appending would leave the subnet carrying
        // both the user's original delegation and the ACI delegation — a conflicting, invalid state
        // that Azure rejects; WithServiceDelegation instead collapses to a single ACI delegation.
        var aciSubnet = vnet.AddSubnet("acisubnet", "10.0.2.0/29")
            .WithServiceDelegation("Microsoft.Netapp/volumes");

        var sqlServer = builder.AddAzureSqlServer("sql");
        var db = sqlServer.AddDatabase("db");

        peSubnet.AddPrivateEndpoint(sqlServer);
        sqlServer.WithAdminDeploymentScriptSubnet(aciSubnet);

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithReference(db);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var delegation = Assert.Single(aciSubnet.Resource.Annotations.OfType<AzureSubnetServiceDelegationAnnotation>());
        Assert.Equal("Microsoft.ContainerInstance/containerGroups", delegation.ServiceName);
    }

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }
}

#pragma warning restore CS0618
