// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREFOUNDRY001 // Type is for evaluation purposes only and is subject to change or removal in future updates.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates.

using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Azure.Provisioning.CognitiveServices;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Foundry.Tests;

public class ManagedComputeDeploymentTests
{
    private const string GemmaA100 = "google--gemma-4-26b-a4b-it--256k-nvidia-a100";
    private const string GemmaH100 = "google--gemma-4-26b-a4b-it--256k-nvidia-h100";

    private static FoundryManagedComputeModel Gemma { get; } = new()
    {
        Name = "google--gemma-4-26b-a4b-it",
        Version = "7",
        HuggingFaceId = "google/gemma-4-26B-A4B-it",
        DeploymentTemplates =
        [
            FoundryManagedComputeDeploymentTemplate.FromName(GemmaA100)!,
            FoundryManagedComputeDeploymentTemplate.FromName(GemmaH100)!,
        ],
        DefaultDeploymentTemplate = GemmaA100,
    };

    [Fact]
    public async Task AddManagedComputeDeployment_EmitsSeparateModule()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma);

        await Verify(chat.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public async Task AddManagedComputeDeployment_HonorsOverrides()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma)
            .WithDeploymentTemplate("256k-nvidia-h100")
            .WithInstances(2)
            .WithDeploymentName("gemma_4")
            .WithProperties(r => r.AcceleratorType = "H100_80GB");

        await Verify(chat.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public async Task AddManagedComputeDeployment_HuggingFaceIdOverloadInfersAccelerator()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var granite = builder.AddFoundry("foundry").AddManagedComputeDeployment(
            "granite", "ibm-granite/granite-4.2-30b", "3", "ibm-granite--granite-4-2-30b--128k-nvidia-2xa100");

        var template = granite.Resource.ResolveDeploymentTemplate();
        Assert.Equal("ibm-granite--granite-4.2-30b", granite.Resource.Model.Name);
        Assert.Equal("A100_80GB", template.AcceleratorType);
        Assert.Equal(2, template.AcceleratorCount);

        await Verify(granite.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public async Task PublishAsExisting_ReferencesExistingDeployment()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma)
            .PublishAsExisting("existing-deployment", resourceGroup: null);

        await Verify(chat.Resource.GetBicepTemplateString(), "bicep");
    }

    [Fact]
    public void ServerlessDeploymentsStayInTheAccountModule()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("foundry");
        foundry.AddDeployment("embeddings", "text-embedding-3-small", "1", "OpenAI");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);

        var accountBicep = foundry.Resource.GetBicepTemplateString();
        var chatBicep = chat.Resource.GetBicepTemplateString();

        Assert.Contains("text-embedding-3-small", accountBicep);
        Assert.DoesNotContain("managedComputeDeployments", accountBicep);
        Assert.DoesNotContain("text-embedding-3-small", chatBicep);
    }

    [Fact]
    public void ConnectionStringMatchesServerlessDeployments()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("foundry");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma).WithDeploymentName("gemma");
        var serverless = foundry.AddDeployment("serverless", "gpt-5-mini", "1", "OpenAI").WithProperties(d => d.DeploymentName = "gemma");

        Assert.Equal(serverless.Resource.ConnectionStringExpression.ValueExpression, chat.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("{foundry.connectionString};Deployment=gemma", chat.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public void ConnectionPropertiesIncludeModelAndOpenAIBaseUri()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma);

        var properties = ((IResourceWithConnectionString)chat.Resource).GetConnectionProperties()
            .ToDictionary(p => p.Key, p => p.Value.ValueExpression);

        Assert.Equal("chat", properties["ModelName"]);
        Assert.Equal("chat", properties["Deployment"]);
        Assert.Equal("HuggingFace", properties["Format"]);
        Assert.Equal("7", properties["Version"]);
        Assert.Equal("{foundry.outputs.aiFoundryApiEndpoint}openai/v1", properties["OpenAIBaseUri"]);
        Assert.True(properties.ContainsKey("Uri"));
    }

    [Fact]
    public void AddManagedComputeDeployment_ThrowsForFoundryLocal()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var foundry = builder.AddFoundry("foundry").RunAsFoundryLocal();

        var exception = Assert.Throws<InvalidOperationException>(() => foundry.AddManagedComputeDeployment("chat", Gemma));
        Assert.Contains("RunAsFoundryLocal()", exception.Message);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("has space")]
    [InlineData("has.dot")]
    public void WithDeploymentName_RejectsInvalidNames(string name)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma);

        Assert.Throws<ArgumentException>(() => chat.WithDeploymentName(name));
    }

    [Fact]
    public void InstancesMustBeAtLeastOne()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma);

        Assert.Throws<ArgumentOutOfRangeException>(() => chat.WithInstances(0));
        Assert.Throws<InvalidOperationException>(() => chat.WithProperties(r => r.Instances = -1));
    }

    [Fact]
    public void WithDeploymentTemplate_UnknownTemplateListsAvailableTemplates()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma);

        var exception = Assert.Throws<InvalidOperationException>(() => chat.WithDeploymentTemplate("8k-nvidia-a10"));
        Assert.Equal(
            $"Deployment template '8k-nvidia-a10' was not found for model 'google--gemma-4-26b-a4b-it'. Available: {GemmaA100}, {GemmaH100}.",
            exception.Message);
    }

    [Fact]
    public void ResolveDeploymentTemplate_AmbiguousSuffixThrows()
    {
        var model = new FoundryManagedComputeModel
        {
            Name = "org--family",
            Version = "1",
            DeploymentTemplates =
            [
                FoundryManagedComputeDeploymentTemplate.FromName("org--family-small--8k-nvidia-a100")!,
                FoundryManagedComputeDeploymentTemplate.FromName("org--family-large--8k-nvidia-a100")!,
            ],
        };

        var exception = Assert.Throws<InvalidOperationException>(() => model.ResolveDeploymentTemplate("8k-nvidia-a100"));
        Assert.Equal(
            "Deployment template '8k-nvidia-a100' is ambiguous for model 'org--family'. Matches: org--family-small--8k-nvidia-a100, org--family-large--8k-nvidia-a100.",
            exception.Message);
    }

    [Theory]
    [InlineData("org--model--32k-nvidia-a100", "A100_80GB", 1)]
    [InlineData("org--model--32k-nvidia-4xh100", "H100_80GB", 4)]
    [InlineData("org--model--32k-h200", "H200_141GB", 1)]
    [InlineData("org--model--32k-amd-mi300x", "MI300_192GB", 1)]
    public void DeploymentTemplateFromName_InfersAccelerator(string name, string acceleratorType, int count)
    {
        var template = FoundryManagedComputeDeploymentTemplate.FromName(name);

        Assert.NotNull(template);
        Assert.Equal(acceleratorType, template.AcceleratorType);
        Assert.Equal(count, template.AcceleratorCount);
        Assert.Equal($"azureml://registries/azure-huggingface/deploymenttemplates/{name}/labels/latest", template.Uri);
    }

    [Fact]
    public void HuggingFaceIdOverloadRequiresAcceleratorWhenItCannotBeInferred()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("foundry");

        var exception = Assert.Throws<ArgumentException>(() => foundry.AddManagedComputeDeployment("first", "org/model", "1", "org--model--nvidia"));
        Assert.Equal("acceleratorType", exception.ParamName);

        var deployment = foundry.AddManagedComputeDeployment("second", "org/model", "1", "org--model--nvidia", acceleratorType: "A100_80GB");
        Assert.Equal("A100_80GB", deployment.Resource.ResolveDeploymentTemplate().AcceleratorType);
    }

    [Fact]
    public async Task ReferencingResourcesGetAccountDefaultRoles()
    {
        using var builder = CreatePublishBuilderWithTargetedRoleAssignments();
        var foundry = builder.AddFoundry("foundry");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);
        var api = builder.AddContainer("api", "api").WithReference(chat);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var defaults = Assert.Single(foundry.Resource.Annotations.OfType<DefaultRoleAssignmentsAnnotation>());
        var assignment = Assert.Single(api.Resource.Annotations.OfType<RoleAssignmentAnnotation>());
        Assert.Same(foundry.Resource, assignment.Target);
        Assert.Equal(defaults.Roles.OrderBy(r => r.Id), assignment.Roles.OrderBy(r => r.Id));
        Assert.Empty(chat.Resource.Annotations.OfType<ReferenceRoleAssignmentAnnotation>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearDefaultRoleAssignmentsOnTheAccountGrantsNoRoles(bool clearBeforeAdd)
    {
        using var builder = CreatePublishBuilderWithTargetedRoleAssignments();
        var foundry = builder.AddFoundry("foundry");
        if (clearBeforeAdd)
        {
            foundry.ClearDefaultRoleAssignments();
        }

        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);
        if (!clearBeforeAdd)
        {
            foundry.ClearDefaultRoleAssignments();
        }

        var api = builder.AddContainer("api", "api").WithReference(chat);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Empty(api.Resource.Annotations.OfType<RoleAssignmentAnnotation>());
        Assert.DoesNotContain(app.Services.GetRequiredService<DistributedApplicationModel>().Resources, r => r.Name == "api-roles-foundry");
    }

    [Fact]
    public async Task ExplicitRoleAssignmentsReplaceAccountDefaults()
    {
        using var builder = CreatePublishBuilderWithTargetedRoleAssignments();
        var foundry = builder.AddFoundry("foundry");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);
        var api = builder.AddContainer("api", "api")
            .WithReference(chat)
            .WithRoleAssignments(foundry, CognitiveServicesBuiltInRole.CognitiveServicesUser);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var assignment = Assert.Single(api.Resource.Annotations.OfType<RoleAssignmentAnnotation>());
        Assert.Same(foundry.Resource, assignment.Target);
        var role = Assert.Single(assignment.Roles);
        Assert.Equal(CognitiveServicesBuiltInRole.CognitiveServicesUser.ToString(), role.Id);
    }

    [Fact]
    public void RunAsFoundryLocal_AfterAddManagedComputeDeployment_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var foundry = builder.AddFoundry("foundry");
        foundry.AddManagedComputeDeployment("chat", Gemma);

        var exception = Assert.Throws<InvalidOperationException>(foundry.RunAsFoundryLocal);
        Assert.Equal(FoundryManagedComputeExtensions.LocalNotSupportedMessage, exception.Message);
    }

    [Fact]
    public void PublishAsExisting_UsesExistingDeploymentNameInConnectionInfo()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma)
            .PublishAsExisting("existing-deployment", resourceGroup: null);

        var properties = ((IResourceWithConnectionString)chat.Resource).GetConnectionProperties()
            .ToDictionary(p => p.Key, p => p.Value.ValueExpression);

        Assert.Equal("{foundry.connectionString};Deployment=existing-deployment", chat.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("existing-deployment", properties["ModelName"]);
        Assert.Equal("existing-deployment", properties["Deployment"]);
    }

    [Fact]
    public void RunAsExisting_WithParameterUsesParameterInConnectionString()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var deploymentName = builder.AddParameter("deploymentName");
        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", Gemma)
            .RunAsExisting(deploymentName, resourceGroupParameter: null);

        Assert.Equal("{foundry.connectionString};Deployment={deploymentName.value}", chat.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public void ModelWithoutDefaultTemplate_CanChooseTemplateLater()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var model = new FoundryManagedComputeModel
        {
            Name = Gemma.Name,
            Version = Gemma.Version,
            DeploymentTemplates = Gemma.DeploymentTemplates,
        };

        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", model)
            .WithDeploymentTemplate("256k-nvidia-h100");

        var bicep = chat.Resource.GetBicepTemplateString();
        Assert.Contains($"deploymenttemplates/{GemmaH100}/labels/latest", bicep);
    }

    [Fact]
    public void ModelWithoutDefaultTemplate_FailsAtBicepGenerationWhenNoTemplateIsChosen()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var model = new FoundryManagedComputeModel
        {
            Name = Gemma.Name,
            Version = Gemma.Version,
            DeploymentTemplates = Gemma.DeploymentTemplates,
        };

        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", model);

        var exception = Assert.Throws<InvalidOperationException>(chat.Resource.GetBicepTemplateString);
        Assert.Equal(
            $"Model 'google--gemma-4-26b-a4b-it' has no default deployment template. Specify one with WithDeploymentTemplate(). Available: {GemmaA100}, {GemmaH100}.",
            exception.Message);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Publish)]
    [InlineData(DistributedApplicationOperation.Run)]
    public void ExistingDeployment_DoesNotRequireTemplate(DistributedApplicationOperation operation)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation);
        var model = new FoundryManagedComputeModel
        {
            Name = Gemma.Name,
            Version = Gemma.Version,
            DeploymentTemplates = Gemma.DeploymentTemplates,
        };

        var chat = builder.AddFoundry("foundry").AddManagedComputeDeployment("chat", model);
        if (operation == DistributedApplicationOperation.Publish)
        {
            chat.PublishAsExisting("existing-deployment", resourceGroup: null);
        }
        else
        {
            chat.RunAsExisting("existing-deployment", resourceGroup: null);
        }

        var bicep = chat.Resource.GetBicepTemplateString();
        Assert.Contains("name: 'existing-deployment'", bicep);
        Assert.DoesNotContain("deploymenttemplates", bicep);
    }

    [Fact]
    public void ModelWithSingleTemplateAndNoDefault_UsesThatTemplate()
    {
        var model = new FoundryManagedComputeModel
        {
            Name = Gemma.Name,
            Version = Gemma.Version,
            DeploymentTemplates = [Gemma.DeploymentTemplates[1]],
        };

        Assert.Equal(GemmaH100, model.ResolveDeploymentTemplate().Name);
    }

    [Fact]
    public void DeploymentIsNotAnIResourceWithParentButIsNestedInTheDashboard()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("foundry");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);

        // https://github.com/microsoft/aspire/issues/22886: IResourceWithParent descendants inherit the account's
        // provisioning state, which would release WaitFor(chat) before the GPUs are ready.
        Assert.IsNotAssignableFrom<IResourceWithParent>(chat.Resource);
        Assert.Same(foundry.Resource, chat.Resource.Parent);

        var relationship = Assert.Single(chat.Resource.Annotations.OfType<ResourceRelationshipAnnotation>());
        Assert.Equal("Parent", relationship.Type);
        Assert.Same(foundry.Resource, relationship.Resource);
    }

    // AddAzureContainerAppEnvironment isn't referenced by this test project; enabling targeted role assignments is what it
    // does for AzureResourcePreparer, which turns references into per-consumer RoleAssignmentAnnotations in publish mode.
    private static IDistributedApplicationTestingBuilder CreatePublishBuilderWithTargetedRoleAssignments()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.Services.Configure<AzureProvisioningOptions>(o => o.SupportsTargetedRoleAssignments = true);
        return builder;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}
