// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREAZURE008 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Hosting.Utils;
using Azure.Provisioning.Storage;

namespace Aspire.Hosting.Azure.Tests;

public class AzureDiagnosticSettingsTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task WithDiagnosticSettings_KeyVault_GeneratesBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var kv = builder.AddAzureKeyVault("kv")
            .WithDiagnosticSettings(logs);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(kv.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_Storage_ReferencesUndeclaredServicesAsExisting()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var storage = builder.AddAzureStorage("storage")
            .WithDiagnosticSettings(logs);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_Storage_UsesDeclaredServices()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var storage = builder.AddAzureStorage("storage")
            .WithDiagnosticSettings(logs);
        storage.AddBlobContainer("images");
        storage.AddQueue("orders");

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_FrontDoor_GeneratesBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var frontDoor = builder.AddAzureFrontDoor("frontdoor")
            .WithDiagnosticSettings(logs);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(frontDoor.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_NetworkSecurityPerimeter_GeneratesBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var nsp = builder.AddNetworkSecurityPerimeter("nsp")
            .WithDiagnosticSettings(logs, new AzureDiagnosticSettingsOptions { Name = "nsp-access-logs" });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(nsp.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_Options_OverrideDefaultsOnlyWhereSupported()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var storage = builder.AddAzureStorage("storage")
            .WithDiagnosticSettings(logs, new AzureDiagnosticSettingsOptions
            {
                Name = "storage-writes",
                LogCategories = { "StorageWrite", "StorageDelete" },
                EnableMetrics = false
            });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        // The account only emits metrics, so with metrics disabled no setting is created for it.
        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_MultipleWorkspaces_AndRepeatedNameReplacesSetting()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var auditLogs = builder.AddAzureLogAnalyticsWorkspace("audit")
            .PublishAsExisting("existing-audit-workspace", "audit-rg");
        var kv = builder.AddAzureKeyVault("kv")
            .WithDiagnosticSettings(logs)
            .WithDiagnosticSettings(auditLogs, new AzureDiagnosticSettingsOptions { Name = "audit", LogCategoryGroups = { "audit" } })
            .WithDiagnosticSettings(auditLogs, new AzureDiagnosticSettingsOptions { Name = "audit", LogCategoryGroups = { "audit" }, EnableMetrics = false });

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(kv.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_ExistingTarget_GeneratesBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var kv = builder.AddAzureKeyVault("kv")
            .PublishAsExisting("existing-kv", "kv-rg")
            .WithDiagnosticSettings(logs);

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(kv.Resource);

        // The resource group of the existing vault is applied as the module scope, so the diagnostic setting
        // is deployed next to the vault.
        await Verify(manifest.ToString(), "json")
            .AppendContentAsFile(bicep, "bicep");
    }

    [Fact]
    public async Task WithDiagnosticSettings_PremiumBlockBlobStorage_OnlyTargetsBlobService()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var storage = builder.AddAzureStorage("storage")
            .ConfigureInfrastructure(infra =>
            {
                var account = infra.GetProvisionableResources().OfType<StorageAccount>().Single();
                account.Kind = StorageKind.BlockBlobStorage;
                account.Sku = new StorageSku { Name = StorageSkuName.PremiumLrs };
            })
            .WithDiagnosticSettings(logs);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public void WithDiagnosticSettings_EmptyName_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
        var kv = builder.AddAzureKeyVault("kv");

        var exception = Assert.Throws<ArgumentException>(() => kv.WithDiagnosticSettings(logs, new AzureDiagnosticSettingsOptions { Name = " " }));
        Assert.Equal("options", exception.ParamName);
    }
}
