// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREFOUNDRY001 // Type is for evaluation purposes only and is subject to change or removal in future updates.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Utils;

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
    public void ReferencingResourcesGetAccountDefaultRoles()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var foundry = builder.AddFoundry("foundry");
        var chat = foundry.AddManagedComputeDeployment("chat", Gemma);

        var annotation = Assert.Single(chat.Resource.Annotations.OfType<ReferenceRoleAssignmentAnnotation>());
        Assert.Same(foundry.Resource, annotation.Target);
        var defaults = Assert.Single(foundry.Resource.Annotations.OfType<DefaultRoleAssignmentsAnnotation>());
        Assert.Equal(defaults.Roles.OrderBy(r => r.Id), annotation.Roles.OrderBy(r => r.Id));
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
}
