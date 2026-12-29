// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.AppContainers;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Azure.Tests;

public class AzureProvisioningResourceTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task PublishAsAzureContainerApp_CreatesAzureContainerAppResource()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        builder.AddAzureContainerAppEnvironment("env");

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
        var apiProject = builder.AddProject<Project>("api", launchProfileName: null);
#pragma warning restore CS0618
        apiProject.PublishAsAzureContainerApp((infrastructure, containerApp) =>
        {
            // This callback should have access to the original resource
            // via the AzureContainerAppResource.TargetResource property
            Assert.IsType<AzureContainerAppResource>(infrastructure.AspireResource);
            var containerAppResource = (AzureContainerAppResource)infrastructure.AspireResource;

            Assert.Same(apiProject.Resource, containerAppResource.TargetResource);
        });

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var project = Assert.Single(model.GetProjectResources());

        // Verify the deployment target was created
        project.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var target);
        var provisioningResource = target?.DeploymentTarget as AzureContainerAppResource;
        Assert.NotNull(provisioningResource);

        // Verify the target resource is accessible
        Assert.Same(apiProject.Resource, provisioningResource.TargetResource);
    }

    [Fact]
    public async Task PublishAsAzureAppServiceWebsite_CreatesAzureWebSiteResource()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        builder.AddAzureAppServiceEnvironment("env");

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
        var apiProject = builder.AddProject<Project>("api", launchProfileName: null);
#pragma warning restore CS0618
        apiProject.PublishAsAzureAppServiceWebsite((infrastructure, website) =>
        {
            // This callback should have access to the original resource
            // via the AzureAppServiceWebSiteResource.TargetResource property
            Assert.IsType<AzureAppServiceWebSiteResource>(infrastructure.AspireResource);
            var webSiteResource = (AzureAppServiceWebSiteResource)infrastructure.AspireResource;

            Assert.Same(apiProject.Resource, webSiteResource.TargetResource);
        });

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var project = Assert.Single(model.GetProjectResources());

        // Verify the deployment target was created
        project.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var target);
        var provisioningResource = target?.DeploymentTarget as AzureAppServiceWebSiteResource;
        Assert.NotNull(provisioningResource);

        // Verify the target resource is accessible
        Assert.Same(apiProject.Resource, provisioningResource.TargetResource);
    }

    [Fact]
    public async Task ContainerResource_WithPublishAsContainerApp_CreatesAzureContainerAppResource()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        builder.AddAzureContainerAppEnvironment("env");

        var container = builder.AddContainer("api", "myimage");
        container.PublishAsAzureContainerApp((infrastructure, containerApp) =>
        {
            // Verify we can access the original container resource
            Assert.IsType<AzureContainerAppResource>(infrastructure.AspireResource);
            var containerAppResource = (AzureContainerAppResource)infrastructure.AspireResource;

            Assert.Same(container.Resource, containerAppResource.TargetResource);
        });

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var containerResource = Assert.Single(model.GetContainerResources());

        // Verify the deployment target was created with the correct type
        containerResource.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var target);
        var provisioningResource = target?.DeploymentTarget as AzureContainerAppResource;
        Assert.NotNull(provisioningResource);

        Assert.Same(container.Resource, provisioningResource.TargetResource);
    }

    [Fact]
    public void SuppressUnusedAzdParameters_InsertsDirectiveOnlyForUnusedAzdParameters()
    {
        var bicep = """
            @description('The location for the resource(s) to be deployed.')
            param location string = resourceGroup().location

            param userPrincipalId string = ''

            param cae_outputs_azure_container_apps_environment_default_domain string

            param env_outputs_azure_container_registry_endpoint string

            param userCustomUnused string

            resource frontdoor 'Microsoft.Cdn/profiles@2025-06-01' = {
              name: 'location${uniqueString(resourceGroup().id, 'location')}'
              tags: {
                'aspire-resource-name': 'location'
              }
              location: 'Global'
            }

            output location string = frontdoor.location
            """;

        var expected = """
            @description('The location for the resource(s) to be deployed.')
            #disable-next-line no-unused-params
            param location string = resourceGroup().location

            #disable-next-line no-unused-params
            param userPrincipalId string = ''

            #disable-next-line no-unused-params
            param cae_outputs_azure_container_apps_environment_default_domain string

            #disable-next-line no-unused-params
            param env_outputs_azure_container_registry_endpoint string

            param userCustomUnused string

            resource frontdoor 'Microsoft.Cdn/profiles@2025-06-01' = {
              name: 'location${uniqueString(resourceGroup().id, 'location')}'
              tags: {
                'aspire-resource-name': 'location'
              }
              location: 'Global'
            }

            output location string = frontdoor.location
            """;

        var environment = new AzureProvisioningResource("env", _ => { });
        var parameters = new Dictionary<string, object?>
        {
            ["cae_outputs_azure_container_apps_environment_default_domain"] = new BicepOutputReference("AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN", environment),
            ["env_outputs_azure_container_registry_endpoint"] = new BicepOutputReference("AZURE_CONTAINER_REGISTRY_ENDPOINT", environment)
        };
        var result = AzureProvisioningResource.SuppressUnusedAzdParameters(bicep, parameters);

        Assert.Equal(expected, result);
        Assert.Equal(expected, AzureProvisioningResource.SuppressUnusedAzdParameters(result, parameters));
    }

    [Fact]
    public void SuppressUnusedAzdParameters_TreatsSafeDereferenceAsMemberAccess()
    {
        var bicep = """
            param location string = resourceGroup().location

            output rgLocation string = resourceGroup().?location ?? 'none'
            """;

        var expected = """
            #disable-next-line no-unused-params
            param location string = resourceGroup().location

            output rgLocation string = resourceGroup().?location ?? 'none'
            """;

        var result = AzureProvisioningResource.SuppressUnusedAzdParameters(bicep, new Dictionary<string, object?>());

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("_azure_container_apps_environment_default_domain", "AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN")]
    [InlineData("_azure_container_registry_endpoint", "AZURE_CONTAINER_REGISTRY_ENDPOINT")]
    public void SuppressUnusedAzdParameters_RequiresMatchingEnvironmentOutputBinding(string suffix, string outputName)
    {
        var environment = new AzureProvisioningResource("env", _ => { });
        var userParameterName = $"user{suffix}";
        var matchingParameterName = $"env_outputs{suffix}";
        var otherParameterName = $"other{suffix}";
        var module = new AzureProvisioningResource("consumer", infrastructure =>
        {
            var userParameter = new ParameterResource("user", _ => "value");
            userParameter.AsProvisioningParameter(infrastructure, userParameterName).Description = "User parameter.";
            new BicepOutputReference(outputName, environment).AsProvisioningParameter(infrastructure, matchingParameterName);
            new BicepOutputReference(outputName.ToLowerInvariant(), environment).AsProvisioningParameter(infrastructure, otherParameterName);
        });

        using var template = module.GetBicepTemplateFile();
        var bicep = File.ReadAllText(template.Path).ReplaceLineEndings("\n");

        Assert.Contains($"@description('User parameter.')\nparam {userParameterName} string", bicep);
        Assert.Contains($"#disable-next-line no-unused-params\nparam {matchingParameterName} string", bicep);
        Assert.Contains($"param {otherParameterName} string", bicep);
        Assert.DoesNotContain($"#disable-next-line no-unused-params\nparam {otherParameterName} string", bicep);
    }

    [Theory]
    [InlineData("location: location")]
    [InlineData("name: 'res-${location}'")]
    [InlineData("location: useDefault ? location : 'eastus'")]
    [InlineData("output loc string = location")]
    public void SuppressUnusedAzdParameters_DoesNotInsertDirectiveWhenParameterIsReferenced(string usageLine)
    {
        var bicep = $"""
            @description('The location for the resource(s) to be deployed.')
            param location string = resourceGroup().location

            {usageLine}
            """;

        var result = AzureProvisioningResource.SuppressUnusedAzdParameters(bicep, new Dictionary<string, object?>());

        Assert.Equal(bicep, result);
    }

    [Fact]
    public async Task WithParameter_ReferenceExpressionWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var secret = builder.AddParameter("subject-secret", secret: true);

        var identity = builder.AddAzureUserAssignedIdentity("mi")
            .WithParameter("fromExpression", ReferenceExpression.Create($"prefix-{secret}"));

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(identity.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithParameter_ReferenceExpressionWithoutSecret_IsNotSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var region = builder.AddParameter("region");

        var identity = builder.AddAzureUserAssignedIdentity("mi")
            .WithParameter("fromExpression", ReferenceExpression.Create($"prefix-{region}"));

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(identity.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithParameter_NestedReferenceExpressionWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var secret = builder.AddParameter("subject-secret", secret: true);

        var inner = ReferenceExpression.Create($"key-{secret}");
        var outer = ReferenceExpression.Create($"prefix-{inner}");

        var identity = builder.AddAzureUserAssignedIdentity("mi")
            .WithParameter("fromExpression", outer);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(identity.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithParameter_ConnectionStringWithSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var password = builder.AddParameter("password", secret: true);

        var db = builder.AddConnectionString("db", ReferenceExpression.Create($"Host=mydb;Password={password}"));

        var identity = builder.AddAzureUserAssignedIdentity("mi")
            .WithParameter("fromConnectionString", db);

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(identity.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task WithParameter_ReferenceExpressionWithKeyVaultSecret_IsSecure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var keyVault = builder.AddAzureKeyVault("kv");
        var secret = keyVault.GetSecret("api-key");

        var identity = builder.AddAzureUserAssignedIdentity("mi")
            .WithParameter("fromExpression", ReferenceExpression.Create($"prefix-{secret}"));

        var (_, bicep) = await AzureManifestUtils.GetManifestWithBicep(identity.Resource);

        await Verify(bicep, extension: "bicep");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }
}
