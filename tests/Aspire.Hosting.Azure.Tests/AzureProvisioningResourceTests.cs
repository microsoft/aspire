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

        var result = AzureProvisioningResource.SuppressUnusedAzdParameters(bicep);

        Assert.Equal(expected, result);
        Assert.Equal(expected, AzureProvisioningResource.SuppressUnusedAzdParameters(result));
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

        var result = AzureProvisioningResource.SuppressUnusedAzdParameters(bicep);

        Assert.Equal(bicep, result);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }
}
