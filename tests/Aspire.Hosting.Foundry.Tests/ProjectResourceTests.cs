// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Aspire.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Foundry.Tests;

public class ProjectResourceTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(EndpointProperty.BrowserOrigins, "{my-project.outputs.endpointOrigin}", "https://account.services.ai.azure.com")]
    [InlineData(EndpointProperty.PrimaryBrowserOrigin, "{my-project.outputs.endpointOrigin}", "https://account.services.ai.azure.com")]
    public async Task BrowserOriginPropertiesUseDeployedProjectAuthority(EndpointProperty property, string expression, string expected)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var project = builder.AddFoundry("account").AddProject("my-project");
        var agent = builder.AddContainer("agent", "image").WithHttpEndpoint(targetPort: 8080);
        project.Resource.Outputs["endpointOrigin"] = "https://account.services.ai.azure.com";

        var value = ((IComputeEnvironmentResource)project.Resource).GetEndpointPropertyExpression(agent.GetEndpoint("http").Property(property));

        Assert.Equal(expression, value.ValueExpression);
        Assert.Equal(expected, await value.GetValueAsync(default));
    }

    [Fact]
    public async Task BrowserOriginOutputRemovesProjectNavigationPath()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var project = builder.AddFoundry("account").AddProject("my-project");

        await Verify(project.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public void AddProject_CreatesProjectWithCorrectParent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var account = builder.AddFoundry("account");
        var project = account.AddProject("my-project");

        Assert.IsType<AzureCognitiveServicesProjectResource>(project.Resource);
        Assert.Equal("my-project", project.Resource.Name);
        Assert.Same(account.Resource, project.Resource.Parent);
    }

    [Fact]
    public void AddProject_ReferencesDefaultContainerRegistryForProvisioningOrdering()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var registry = project.Resource.ContainerRegistry;
        Assert.NotNull(registry);
        Assert.Same(project.Resource.DefaultContainerRegistry, registry);
    }

    [Fact]
    public void AddProject_InRunMode_DoesNotCreateDefaultContainerRegistry()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        Assert.DoesNotContain(builder.Resources, r => r.Name == "my-project-acr");
        Assert.Empty(builder.Resources.OfType<AzureContainerRegistryResource>());
        Assert.Null(project.Resource.DefaultContainerRegistry);
        Assert.Null(project.Resource.ContainerRegistry);
    }

    [Fact]
    public void WithAzureContainerRegistry_ReferencesExplicitContainerRegistryForProvisioningOrdering()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var registry = builder.AddAzureContainerRegistry("registry");
        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithAzureContainerRegistry(registry);

        Assert.Same(registry.Resource, project.Resource.ContainerRegistry);
        Assert.True(project.Resource.TryGetLastAnnotation<ContainerRegistryReferenceAnnotation>(out var annotation));
        Assert.Same(registry.Resource, annotation.Registry);
    }

    [Fact]
    public async Task WithAzureContainerRegistry_RemovesDefaultContainerRegistryDuringBeforeStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var registry = builder.AddAzureContainerRegistry("acr");
        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithAzureContainerRegistry(registry);

        var defaultRegistry = project.Resource.DefaultContainerRegistry;
        Assert.NotNull(defaultRegistry);
        Assert.Contains(defaultRegistry, builder.Resources);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var registries = model.Resources.OfType<AzureContainerRegistryResource>().ToList();
        Assert.Single(registries);
        Assert.Same(registry.Resource, registries[0]);
        Assert.DoesNotContain(defaultRegistry, registries);
    }

    [Fact]
    public async Task AddProject_WithoutHostedAgents_RemovesDefaultContainerRegistryDuringBeforeStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var defaultRegistry = project.Resource.DefaultContainerRegistry;
        Assert.NotNull(defaultRegistry);
        Assert.Contains(defaultRegistry, builder.Resources);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var registries = model.Resources.OfType<AzureContainerRegistryResource>().ToList();
        Assert.DoesNotContain(defaultRegistry, registries);
        Assert.Null(project.Resource.DefaultContainerRegistry);
    }

    [Fact]
    public async Task AddProject_WithUnregisteredComputeResource_ThrowsActionableErrorDuringBeforeStart()
    {
        using var builder = CreateNonManifestPublishBuilder();
        builder.AddFoundry("account")
            .AddProject("my-project");
        builder.AddPythonApp("worker", "./worker.py", "main:app");

        using var app = builder.Build();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExecuteBeforeStartHooksAsync(app, default));
        var innerException = Assert.IsType<InvalidOperationException>(exception.InnerException);

        Assert.Equal(
            "Compute resource(s) 'worker' are assigned to Microsoft Foundry project 'my-project' but are not configured as hosted agents. " +
            "Register each resource with '.AsHostedAgent(project)' (or 'asHostedAgent(project)' in polyglot app hosts), or assign it to a different compute environment.",
            innerException.Message);
    }

    [Fact]
    public async Task AddProject_WithHostedAgent_AllowsBeforeStart()
    {
        using var builder = CreateNonManifestPublishBuilder();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");
        builder.AddPythonApp("worker", "./worker.py", "main:app")
            .AsHostedAgent(project);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
    }

    [Fact]
    public async Task AddProject_WithPrebuiltContainer_DoesNotRequireHostedAgentRegistrationDuringBeforeStart()
    {
        using var builder = CreateNonManifestPublishBuilder();
        builder.AddFoundry("account")
            .AddProject("my-project");
        builder.AddContainer("prebuilt", "prebuilt:1");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
    }

    [Fact]
    public async Task AddProject_WithExcludedBuildResource_DoesNotRequireHostedAgentRegistrationDuringBeforeStart()
    {
        using var builder = CreateNonManifestPublishBuilder();
        builder.AddFoundry("account")
            .AddProject("my-project");
        builder.AddPythonApp("local-tool", "./worker.py", "main:app")
            .ExcludeFromManifest();

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
    }

    [Fact]
    public async Task AddProject_WithManifestPublisher_AllowsUnregisteredComputeResourceDuringBeforeStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddFoundry("account")
            .AddProject("my-project");
        builder.AddPythonApp("worker", "./worker.py", "main:app");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
    }

    private static IDistributedApplicationTestingBuilder CreateNonManifestPublishBuilder() =>
        TestDistributedApplicationBuilder.Create(
            "AppHost:Operation=publish",
            "Publishing:Publisher=test",
            "Pipeline:OutputPath=./",
            "Pipeline:LogLevel=information",
            "Pipeline:Step=publish");

    [Fact]
    public void ConnectionStringExpression_HasCorrectFormat()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var expr = project.Resource.ConnectionStringExpression;
        Assert.Equal("Endpoint={my-project.outputs.endpoint}", expr.ValueExpression);
    }

    [Fact]
    public void UriExpression_ReferencesEndpointOutput()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var expr = project.Resource.UriExpression;
        Assert.Equal("{my-project.outputs.endpoint}", expr.ValueExpression);
    }

    [Fact]
    public void GetConnectionProperties_ReturnsUriAndConnectionString()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var properties = ((IResourceWithConnectionString)project.Resource)
            .GetConnectionProperties()
            .ToArray();

        Assert.Equal(3, properties.Length);
        Assert.Equal("Uri", properties[0].Key);
        Assert.Equal("{my-project.outputs.endpoint}", properties[0].Value.ValueExpression);
        Assert.Equal("ConnectionString", properties[1].Key);
        Assert.Equal("ApplicationInsightsConnectionString", properties[2].Key);
        Assert.Equal("{my-project.outputs.APPLICATION_INSIGHTS_CONNECTION_STRING}", properties[2].Value.ValueExpression);
    }

    [Fact]
    public void WithAppInsights_SetsAppInsightsResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var appInsights = builder.AddAzureApplicationInsights("ai");
        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithAppInsights(appInsights);

        Assert.Same(appInsights.Resource, project.Resource.AppInsights);
    }

    [Fact]
    public void AddModelDeployment_AddsDeploymentToParentFoundry()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var deployment = project.AddModelDeployment("chat", "gpt-4", "1.0", "OpenAI");

        Assert.NotNull(deployment);
        Assert.Equal("chat", deployment.Resource.Name);
        Assert.Equal("gpt-4", deployment.Resource.ModelName);
    }

    [Fact]
    public void AddModelDeployment_WithModel_AddsDeployment()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        var model = new FoundryModel { Name = "gpt-4", Version = "1.0", Format = "OpenAI" };
        var deployment = project.AddModelDeployment("chat", model);

        Assert.NotNull(deployment);
        Assert.Equal("chat", deployment.Resource.Name);
    }

    [Fact]
    public void AddCapabilityHost_SetsCapabilityHostConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cosmosDb = builder.AddAzureCosmosDB("cosmos");
        var storage = builder.AddAzureStorage("storage");
        var search = builder.AddAzureSearch("search");

        var project = builder.AddFoundry("account")
            .AddProject("my-project");

        project.AddCapabilityHost("cap-host")
            .WithCosmosDB(cosmosDb)
            .WithStorage(storage)
            .WithSearch(search);

        Assert.NotNull(project.Resource.CapabilityHostConfiguration);
        Assert.Equal("cap-host", project.Resource.CapabilityHostConfiguration.Name);
        Assert.Same(cosmosDb.Resource, project.Resource.CapabilityHostConfiguration.CosmosDB);
        Assert.Same(storage.Resource, project.Resource.CapabilityHostConfiguration.Storage);
        Assert.Same(search.Resource, project.Resource.CapabilityHostConfiguration.Search);
    }

    [Fact]
    public void AddCapabilityHost_WithOptionalOpenAI_SetsAzureOpenAI()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cosmosDb = builder.AddAzureCosmosDB("cosmos");
        var storage = builder.AddAzureStorage("storage");
        var search = builder.AddAzureSearch("search");
        var foundry = builder.AddFoundry("account");

        var project = foundry.AddProject("my-project");

        project.AddCapabilityHost("cap-host")
            .WithCosmosDB(cosmosDb)
            .WithStorage(storage)
            .WithSearch(search)
            .WithAzureOpenAI(foundry);

        Assert.NotNull(project.Resource.CapabilityHostConfiguration);
        Assert.Same(foundry.Resource, project.Resource.CapabilityHostConfiguration.AzureOpenAI);
    }

    [Fact]
    public async Task AddCapabilityHost_GeneratesBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var cosmosDb = builder.AddAzureCosmosDB("cosmos");
        var storage = builder.AddAzureStorage("storage");
        var search = builder.AddAzureSearch("search");
        var foundry = builder.AddFoundry("account");

        var project = foundry.AddProject("my-project");

        project.AddCapabilityHost("cap-host")
            .WithCosmosDB(cosmosDb)
            .WithStorage(storage)
            .WithSearch(search)
            .WithAzureOpenAI(foundry);

        await Verify(project.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public async Task AddCapabilityHost_WithResourcesInOtherResourceGroups_PublishesSeparateModules()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputHelper, workspace.Path);
        var searchResourceGroup = builder.AddParameter("search-rg");
        var cosmosDb = builder.AddAzureCosmosDB("cosmos").PublishAsExisting("existing-cosmos", "cosmos-rg");
        var storage = builder.AddAzureStorage("storage");
        var search = builder.AddAzureSearch("search").PublishAsExisting(builder.AddParameter("search-name"), searchResourceGroup);
        var foundry = builder.AddFoundry("account");

        foundry.AddProject("my-project")
            .AddCapabilityHost("cap-host")
            .WithCosmosDB(cosmosDb)
            .WithStorage(storage)
            .WithSearch(search)
            .WithAzureOpenAI(foundry);

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        // Role assignments must be in modules scoped to their target's resource group, and main.bicep must deploy them
        // in the order: project, role assignments, capability host, Cosmos DB data access.
        await Verify(ReadModule("main.bicep"), "bicep")
            .AppendContentAsFile(ReadModule("my-project"), "bicep")
            .AppendContentAsFile(ReadModule("my-project-caphost-roles-cosmos"), "bicep")
            .AppendContentAsFile(ReadModule("my-project-caphost-roles-search"), "bicep")
            .AppendContentAsFile(ReadModule("my-project-caphost"), "bicep")
            .AppendContentAsFile(ReadModule("my-project-caphost-data-cosmos"), "bicep");

        string ReadModule(string name) => File.ReadAllText(name.EndsWith(".bicep", StringComparison.Ordinal)
            ? Path.Combine(workspace.Path, name)
            : Path.Combine(workspace.Path, name, $"{name}.bicep"));
    }

    [Fact]
    public async Task AddCapabilityHost_WithExistingResourcesInSameResourceGroup_DoesNotAddModules()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var project = builder.AddFoundry("account").AddProject("my-project");
        project.AddCapabilityHost("cap-host")
            .WithCosmosDB(builder.AddAzureCosmosDB("cosmos").PublishAsExisting("existing-cosmos", resourceGroup: null))
            .WithStorage(builder.AddAzureStorage("storage"))
            .WithSearch(builder.AddAzureSearch("search"));

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        Assert.Equal(
            ["account", "cosmos", "my-project", "search", "storage"],
            model.Resources.OfType<AzureProvisioningResource>().Select(resource => resource.Name).Order());
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}
