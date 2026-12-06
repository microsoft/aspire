// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable AZPROVISION001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Azure.Provisioning;
using Azure.Provisioning.CosmosDB;
using Azure.Provisioning.EventHubs;
using Azure.Provisioning.KeyVault;
using Azure.Provisioning.Network;
using Azure.Provisioning.ServiceBus;
using Azure.Provisioning.Sql;
using Azure.Provisioning.Storage;

namespace Aspire.Hosting.Azure.Tests;

public class AzureNetworkSecurityPerimeterExtensionsTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public void AddNetworkSecurityPerimeter_CreatesResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");

        Assert.NotNull(nsp);
        Assert.Equal("my-nsp", nsp.Resource.Name);
        Assert.IsType<AzureNetworkSecurityPerimeterResource>(nsp.Resource);
    }

    [Fact]
    public void AddNetworkSecurityPerimeter_InRunMode_DoesNotAddToBuilder()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");

        Assert.DoesNotContain(nsp.Resource, builder.Resources);
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_WithAccessRules_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-my-ip",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                AddressPrefixes = { "203.0.113.0/24" }
            })
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-outbound-fqdn",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Outbound,
                FullyQualifiedDomainNames = { "*.blob.core.windows.net" }
            });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_WithSubscriptionRule_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-subscription",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                Subscriptions = { "/subscriptions/00000000-0000-0000-0000-000000000001" }
            });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_WithParameterBasedAccessRules_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var inboundAddressPrefix = builder.AddParameter("inboundAddressPrefix");
        var allowedSubscription = builder.AddParameter("allowedSubscription");
        var outboundFqdn = builder.AddParameter("outboundFqdn");
        var allowedServiceTag = builder.AddParameter("allowedServiceTag");
        var secondAllowedServiceTag = builder.AddParameter("secondAllowedServiceTag");

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-my-ip",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                AddressPrefixes = { "203.0.113.0/24" },
                AddressPrefixReferences = { ReferenceExpression.Create($"{inboundAddressPrefix}") }
            })
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-subscription",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                Subscriptions = { "/subscriptions/00000000-0000-0000-0000-000000000001" },
                SubscriptionReferences = { ReferenceExpression.Create($"{allowedSubscription}") }
            })
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-service-tag",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                ServiceTags = { AzureServiceTags.AzureMonitor, AzureServiceTags.AzureKeyVault },
                ServiceTagReferences =
                {
                    ReferenceExpression.Create($"{allowedServiceTag}"),
                    ReferenceExpression.Create($"{secondAllowedServiceTag}")
                }
            })
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-outbound-fqdn",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Outbound,
                FullyQualifiedDomainNames = { "*.blob.core.windows.net" },
                FullyQualifiedDomainNameReferences = { ReferenceExpression.Create($"{outboundFqdn}") }
            });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_WithStorageAssociation_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");
        var storage = builder.AddAzureStorage("storage");

        storage.WithNetworkSecurityPerimeter(nsp);

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_WithMultipleAssociations_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-my-ip",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                AddressPrefixes = { "203.0.113.0/24" }
            });

        var storage = builder.AddAzureStorage("storage");
        var keyVault = builder.AddAzureKeyVault("kv");

        storage.WithNetworkSecurityPerimeter(nsp);
        keyVault.WithNetworkSecurityPerimeter(nsp, NetworkSecurityPerimeterAssociationAccessMode.Learning);

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddNetworkSecurityPerimeter_ReferencesWithSameNormalizedName_UseDistinctParameters()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var storageRegion = builder.AddParameter("storage-region");
        var region = builder.AddParameter("region");

        // "{storage-region.value}" and "Storage.{region.value}" both normalize to "storage_region_value".
        // "storage_region_value_2" is already taken by an unrelated literal, so it must not be reused either.
        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithParameter("storage_region_value_2", "reserved")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-storage-region",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                AddressPrefixReferences = { ReferenceExpression.Create($"{storageRegion}") }
            })
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-regional-storage-tag",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                ServiceTagReferences =
                {
                    ReferenceExpression.Create($"Storage.{region}"),
                    ReferenceExpression.Create($"Storage.{region}")
                }
            });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        Assert.Collection(nsp.Resource.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal),
            p =>
            {
                Assert.Equal("storage_region_value", p.Key);
                Assert.Equal("{storage-region.value}", Assert.IsAssignableFrom<IManifestExpressionProvider>(p.Value).ValueExpression);
            },
            p =>
            {
                Assert.Equal("storage_region_value_2", p.Key);
                Assert.Equal("reserved", p.Value);
            },
            p =>
            {
                Assert.Equal("storage_region_value_3", p.Key);
                Assert.Equal("Storage.{region.value}", Assert.IsAssignableFrom<IManifestExpressionProvider>(p.Value).ValueExpression);
            });

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public void WithAccessRule_DuplicateName_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp")
            .WithAccessRule(new AzureNspAccessRule
            {
                Name = "allow-my-ip",
                Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
                AddressPrefixes = { "203.0.113.0/24" }
            });

        var exception = Assert.Throws<ArgumentException>(() => nsp.WithAccessRule(new AzureNspAccessRule
        {
            Name = "ALLOW-MY-IP",
            Direction = NetworkSecurityPerimeterAccessRuleDirection.Inbound,
            AddressPrefixes = { "10.0.0.0/8" }
        }));

        Assert.Contains("allow-my-ip", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssociateWith_DuplicateAssociationName_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");
        var storage = builder.AddAzureStorage("storage");

        storage.WithNetworkSecurityPerimeter(nsp);

        var exception = Assert.Throws<ArgumentException>(() => storage.WithNetworkSecurityPerimeter(nsp));

        Assert.Contains("storage-assoc", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithNetworkSecurityPerimeter_EnforcedMode_AddsEnforcedAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");
        var storage = builder.AddAzureStorage("storage");
        var keyVault = builder.AddAzureKeyVault("kv");

        storage.WithNetworkSecurityPerimeter(nsp);
        keyVault.WithNetworkSecurityPerimeter(nsp, NetworkSecurityPerimeterAssociationAccessMode.Learning);

        var annotation = Assert.Single(storage.Resource.Annotations.OfType<NetworkSecurityPerimeterEnforcedAnnotation>());
        Assert.Same(nsp.Resource, annotation.NetworkSecurityPerimeterResource);
        Assert.Empty(keyVault.Resource.Annotations.OfType<NetworkSecurityPerimeterEnforcedAnnotation>());
    }

    [Fact]
    public void WithNetworkSecurityPerimeter_EnforcedModeInRunMode_DoesNotAddEnforcedAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");
        var keyVault = builder.AddAzureKeyVault("kv")
            .WithNetworkSecurityPerimeter(nsp);

        Assert.Empty(keyVault.Resource.Annotations.OfType<NetworkSecurityPerimeterEnforcedAnnotation>());
    }

    [Theory]
    [InlineData("keyvault", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("keyvault", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("keyvault", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, null)]
    [InlineData("keyvault", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    [InlineData("storage", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("storage", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("storage", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, null)]
    [InlineData("storage", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    [InlineData("cosmos", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("cosmos", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("cosmos", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, null)]
    [InlineData("cosmos", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    [InlineData("eventhubs", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("eventhubs", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("eventhubs", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, "Enabled")]
    [InlineData("eventhubs", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    [InlineData("servicebus", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("servicebus", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("servicebus", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, "Enabled")]
    [InlineData("servicebus", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    [InlineData("sql", NetworkSecurityPerimeterAssociationAccessMode.Enforced, false, "SecuredByPerimeter")]
    [InlineData("sql", NetworkSecurityPerimeterAssociationAccessMode.Enforced, true, "SecuredByPerimeter")]
    [InlineData("sql", NetworkSecurityPerimeterAssociationAccessMode.Learning, false, "Enabled")]
    [InlineData("sql", NetworkSecurityPerimeterAssociationAccessMode.Learning, true, "Disabled")]
    public async Task WithNetworkSecurityPerimeter_SetsPublicNetworkAccess(
        string service,
        NetworkSecurityPerimeterAssociationAccessMode accessMode,
        bool withPrivateEndpoint,
        string? expectedPublicNetworkAccess)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var nsp = builder.AddNetworkSecurityPerimeter("my-nsp");
        var subnet = builder.AddAzureVirtualNetwork("myvnet").AddSubnet("pesubnet", "10.0.1.0/24");

        // Captured from a ConfigureInfrastructure callback, which runs after the integration's defaults are applied.
        string? publicNetworkAccess = null;

        AzureProvisioningResource resource;
        switch (service)
        {
            case "keyvault":
                var keyVault = builder.AddAzureKeyVault(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<KeyVaultService>().Single().Properties.PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(keyVault);
                }
                resource = keyVault.Resource;
                break;
            case "storage":
                var storage = builder.AddAzureStorage(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<StorageAccount>().Single().PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(storage.AddBlobs("blobs"));
                }
                resource = storage.Resource;
                break;
            case "cosmos":
                var cosmos = builder.AddAzureCosmosDB(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<CosmosDBAccount>().Single().PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(cosmos);
                }
                resource = cosmos.Resource;
                break;
            case "eventhubs":
                var eventHubs = builder.AddAzureEventHubs(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<EventHubsNamespace>().Single().PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(eventHubs);
                }
                resource = eventHubs.Resource;
                break;
            case "servicebus":
                var serviceBus = builder.AddAzureServiceBus(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<ServiceBusNamespace>().Single().PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(serviceBus);
                }
                resource = serviceBus.Resource;
                break;
            case "sql":
                var sql = builder.AddAzureSqlServer(service).WithNetworkSecurityPerimeter(nsp, accessMode)
                    .ConfigureInfrastructure(infra => publicNetworkAccess = GetValue(infra.GetProvisionableResources().OfType<SqlServer>().Single().PublicNetworkAccess));
                if (withPrivateEndpoint)
                {
                    subnet.AddPrivateEndpoint(sql);
                }
                resource = sql.Resource;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(service));
        }

        await AzureManifestUtils.GetManifestWithBicep(resource);

        Assert.Equal(expectedPublicNetworkAccess, publicNetworkAccess);
    }

    private static string? GetValue<T>(BicepValue<T> value) =>
        value.IsEmpty ? null : value.Value?.ToString();
}
