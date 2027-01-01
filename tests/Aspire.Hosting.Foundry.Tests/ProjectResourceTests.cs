// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Azure.Provisioning.CognitiveServices;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Foundry.Tests;

public class ProjectResourceTests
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
    public async Task WithRoleAssignments_GrantsRoleToProjectIdentityOnParentAccount()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundryUserRole = (CognitiveServicesBuiltInRole)FoundryResource.FoundryUserRoleDefinitionId;

        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithRoleAssignments(foundryUserRole);

        var role = Assert.Single(project.Resource.ParentRoleAssignments);
        Assert.Equal(FoundryResource.FoundryUserRoleDefinitionId, role.Id);
        Assert.Equal("Foundry User", role.Name);

        await Verify(project.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public void WithRoleAssignments_FoundryRoleMapsToFoundryUser()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithRoleAssignments(FoundryRole.FoundryUser);

        var role = Assert.Single(project.Resource.ParentRoleAssignments);
        Assert.Equal(FoundryResource.FoundryUserRoleDefinitionId, role.Id);
        Assert.Equal("Foundry User", role.Name);
    }

    [Fact]
    public void WithRoleAssignments_FoundryUserRoleIdsDifferingOnlyByCaseAreDeduplicated()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var lowerCaseRole = (CognitiveServicesBuiltInRole)FoundryResource.FoundryUserRoleDefinitionId.ToLowerInvariant();
        var upperCaseRole = (CognitiveServicesBuiltInRole)FoundryResource.FoundryUserRoleDefinitionId.ToUpperInvariant();

        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithRoleAssignments(lowerCaseRole, upperCaseRole);

        var role = Assert.Single(project.Resource.ParentRoleAssignments);
        Assert.Equal(FoundryResource.FoundryUserRoleDefinitionId, role.Id);
        Assert.Equal("Foundry User", role.Name);
    }

    [Fact]
    public void WithRoleAssignments_AccountLevelFoundryUserRoleMatchesHostedAgentReferenceRole()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("account");
        var upperCaseRole = (CognitiveServicesBuiltInRole)FoundryResource.FoundryUserRoleDefinitionId.ToUpperInvariant();

        var api = builder.AddContainer("api", "image")
            .WithRoleAssignments(foundry, upperCaseRole);

        var annotation = Assert.Single(api.Resource.Annotations.OfType<RoleAssignmentAnnotation>());
        var role = Assert.Single(annotation.Roles);

        // Hosted agent references grant the same role with this exact ID and name. The two must be equal so
        // the role assignments are merged into one instead of producing duplicate Azure role assignments.
        var hostedAgentReferenceRole = new RoleDefinition(FoundryResource.FoundryUserRoleDefinitionId, "Foundry User");
        Assert.Equal(hostedAgentReferenceRole, role);
        Assert.Single(new HashSet<RoleDefinition>(annotation.Roles) { hostedAgentReferenceRole });
    }

    [Fact]
    public void WithRoleAssignments_OpenAIUserAssignedOnceWhenCapabilityHostUsesParentAccount()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var cosmosDb = builder.AddAzureCosmosDB("cosmos");
        var storage = builder.AddAzureStorage("storage");
        var search = builder.AddAzureSearch("search");
        var foundry = builder.AddFoundry("account");

        var project = foundry.AddProject("my-project")
            .WithRoleAssignments(FoundryRole.CognitiveServicesOpenAIUser);

        project.AddCapabilityHost("cap-host")
            .WithCosmosDB(cosmosDb)
            .WithStorage(storage)
            .WithSearch(search)
            .WithAzureOpenAI(foundry);

        var bicep = project.Resource.GetBicepTemplateString();
        var openAiUserRoleId = CognitiveServicesBuiltInRole.CognitiveServicesOpenAIUser.ToString().ToLowerInvariant();

        // The parent role assignment loop and the capability host both scope the assignment to the same
        // account, so only one may be emitted. Two would carry the same name and scope, and ARM rejects a
        // template that defines the same resource twice.
        Assert.Equal(1, CountRoleAssignmentsFor(bicep, openAiUserRoleId));

        // The host has to wait for the assignment the parent loop emits. Without the dependency Bicep can
        // create the capability host before the project has access to the account.
        var capHostBlock = Regex.Match(
            bicep,
            @"resource \w*_caphost 'Microsoft\.CognitiveServices/accounts/capabilityHosts@[^']+' = \{[\s\S]*?\n\}").Value;
        Assert.NotEmpty(capHostBlock);

        var assignmentSymbol = Regex.Match(
            bicep,
            @"resource (\w+) 'Microsoft\.Authorization/roleAssignments@[^']+' = \{[\s\S]*?roleDefinitionId: subscriptionResourceId\('Microsoft\.Authorization/roleDefinitions', '" + Regex.Escape(openAiUserRoleId) + @"'\)[\s\S]*?\n\}").Groups[1].Value;
        Assert.NotEmpty(assignmentSymbol);
        Assert.Contains(assignmentSymbol, capHostBlock);
    }

    [Fact]
    public void WithRoleAssignments_RoleIdsDifferingOnlyByCaseAreDeduplicatedForOtherRoles()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var role = CognitiveServicesBuiltInRole.CognitiveServicesUser;
        var lowerCaseRole = (CognitiveServicesBuiltInRole)role.ToString().ToLowerInvariant();
        var upperCaseRole = (CognitiveServicesBuiltInRole)role.ToString().ToUpperInvariant();

        var project = builder.AddFoundry("account")
            .AddProject("my-project")
            .WithRoleAssignments(lowerCaseRole, upperCaseRole);

        var definition = Assert.Single(project.Resource.ParentRoleAssignments);
        Assert.Equal(role.ToString().ToLowerInvariant(), definition.Id);
        Assert.Equal(CognitiveServicesBuiltInRole.GetBuiltInRoleName(role), definition.Name);

        var bicep = project.Resource.GetBicepTemplateString();
        Assert.Equal(1, CountRoleAssignmentsFor(bicep, role.ToString().ToLowerInvariant()));
    }

    private static int CountRoleAssignmentsFor(string bicep, string roleDefinitionId)
    {
        var pattern = $@"roleDefinitionId: subscriptionResourceId\('Microsoft\.Authorization/roleDefinitions', '{Regex.Escape(roleDefinitionId)}'\)";
        return Regex.Matches(bicep, pattern).Count;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}
