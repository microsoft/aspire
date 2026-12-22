// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREPIPELINES003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIRECONTAINERRUNTIME001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREACAEXPRESS001
#pragma warning disable ASPIRESLICES001 // Tests the experimental slice deployment APIs.

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Provisioning;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.Provisioning;
using Aspire.Hosting.Azure.Provisioning.Internal;
using Aspire.Hosting.Foundry;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Tests;
using Aspire.Hosting.Tests.Publishing;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aspire.TestUtilities;

namespace Aspire.Hosting.Azure.Tests;

public class AzureDeployerTests(ITestOutputHelper testOutputHelper)
{
    private const string TestSubscriptionId = "12345678-1234-1234-1234-123456789012";
    private const string TestResourceGroupName = "test-rg";
    private static readonly Guid s_testTenantId = Guid.Parse("87654321-4321-4321-4321-210987654321");

    private static string GetTestResourceId(string resourcePath) => $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}{resourcePath}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedDeployOnlyAllowsRawBicepDependenciesInTheSlice(bool includeDependency)
    {
        using var builder = CreateScopedBuilder();
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var provisioner = new NoOpBicepProvisioner { CanReuse = resource => !includeDependency && resource.Name == "dependency" };
        ConfigureTestServices(builder, activityReporter: reporter, bicepProvisioner: provisioner, deploymentStateManager: CreateSavedAzureDeployment());

        var slice = builder.AddSlice("catalog");
        var dependency = builder.AddBicepTemplateString("dependency", "output value string = 'test'");
        if (includeDependency)
        {
            dependency.WithSlices(slice);
        }
        builder.AddBicepTemplateString("selected", "param value string\noutput result string = value")
            .WithParameter("value", dependency.GetOutput("value"))
            .WithSlices(slice);
        builder.AddBicepTemplateString("other", "output value string = 'test'");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        if (!includeDependency)
        {
            Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
            Assert.Empty(provisioner.ProvisionedResources);
            Assert.Contains(reporter.CompletedTasks, task => task.CompletionState == CompletionState.CompletedWithError &&
                task.CompletionMessage?.Contains("Add **dependency** to the slice or run a full `aspire deploy`.", StringComparison.Ordinal) == true);
        }
        else
        {
            Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);
            Assert.Equal(["dependency", "selected"], provisioner.ProvisionedResources);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullDeployRefreshesChangedBindingsForLaterScopedReuse(bool removeOverride)
    {
        var state = CreateSavedAzureDeployment();
        var arm = ProvisioningTestHelpers.CreateArmClientProvider(new Dictionary<string, object> { ["value"] = new { value = "output" } });
        var original = await DeployAsync(scoped: false, previousBindings: true);
        Assert.Contains(original.CompletedTasks, task => task.CompletionMessage == "Successfully provisioned **dependency**");
        var before = await GetSavedBindingsAsync();
        Assert.Equal(removeOverride ? """{"flavor":{"value":"custom"},"location":{"value":"westus2"}}""" :
            """{"location":{"value":"westus2"}}""", before);

        var scoped = await DeployAsync(scoped: true, previousBindings: false);
        Assert.Equal(CompletionState.CompletedWithError, scoped.ResultCompletionState);
        Assert.Contains(scoped.CompletedTasks, task => task.CompletionState == CompletionState.CompletedWithError &&
            task.CompletionMessage?.Contains(AzureEnvironmentResource.ScopedDeploymentRequiresFullDeployMessage, StringComparison.Ordinal) == true);
        Assert.Equal(before, await GetSavedBindingsAsync());

        var full = await DeployAsync(scoped: false, previousBindings: false);
        Assert.Contains(full.CompletedTasks, task => task.CompletionMessage == "Successfully provisioned **dependency**");
        var updated = JsonNode.Parse(await GetSavedBindingsAsync())!.AsObject();
        if (removeOverride)
        {
            Assert.Equal("""{"location":{"value":"westus2"}}""", updated.ToJsonString());
        }
        else
        {
            Assert.Collection(updated,
                binding =>
                {
                    Assert.Equal("userPrincipalId", binding.Key);
                    Assert.Equal("11111111-2222-3333-4444-555555555555", binding.Value!["value"]!.GetValue<string>());
                },
                binding =>
                {
                    Assert.Equal("location", binding.Key);
                    Assert.Equal("westus2", binding.Value!["value"]!.GetValue<string>());
                });
        }

        var recovered = await DeployAsync(scoped: true, previousBindings: false);
        Assert.Contains(recovered.CompletedTasks, task => task.CompletionMessage == "Using existing deployment for **dependency**");

        async Task<string> GetSavedBindingsAsync()
        {
            var deployment = await state.AcquireSectionAsync("Azure:Deployments:dependency", TestContext.Current.CancellationToken);
            return deployment.Data[BicepUtilities.DeploymentStateParametersKey]!.GetValue<string>();
        }

        async Task<TestPipelineActivityReporter> DeployAsync(bool scoped, bool previousBindings)
        {
            using var builder = scoped ? CreateScopedBuilder() :
                TestDistributedApplicationBuilder.Create(testOutputHelper, "--operation", "publish", "--step", "deploy");
            var reporter = new TestPipelineActivityReporter(testOutputHelper);
            ConfigureTestServices(builder, activityReporter: reporter, armClientProvider: arm, deploymentStateManager: state);
            var dependency = builder.AddAzureInfrastructure("dependency", infrastructure =>
            {
                var flavor = new ProvisioningParameter("flavor", typeof(string)) { Value = "default" };
                infrastructure.Add(flavor);
                infrastructure.Add(new ProvisioningOutput("value", typeof(string)) { Value = flavor });
            });
            if (removeOverride && previousBindings)
            {
                dependency.WithParameter("flavor", "custom");
            }
            if (!removeOverride && !previousBindings)
            {
                dependency.WithParameter(AzureBicepResource.KnownParameters.UserPrincipalId);
            }
            builder.AddBicepTemplateString("selected", "param location string\nparam value string\noutput result string = value")
                .WithParameter("value", dependency.GetOutput("value"))
                .WithSlices(builder.AddSlice("catalog"));

            using var app = builder.Build();
            await app.RunAsync().DefaultTimeout();
            return reporter;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedDeployInitializesParametersUsedOnlyInBicepScope(bool useExistingResourceAnnotation)
    {
        using var builder = CreateScopedBuilder();
        var state = CreateSavedAzureDeployment();
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: reporter, bicepProvisioner: new NoOpBicepProvisioner(), deploymentStateManager: state);

        var group = builder.AddParameter("scope-group", TestResourceGroupName);
        var subscription = builder.AddParameter("scope-subscription", TestSubscriptionId);
        builder.AddParameter("unused", "unused");
        var selected = builder.AddBicepTemplateString("selected", "output value string = 'test'")
            .WithSlices(builder.AddSlice("catalog"));
        if (useExistingResourceAnnotation)
        {
            selected.WithAnnotation(new ExistingAzureResourceAnnotation("selected", group.Resource, subscription.Resource));
        }
        else
        {
            selected.Resource.Scope = new AzureBicepResourceScope(group.Resource, subscription.Resource);
        }

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.Contains(reporter.CompletedSteps, step => step.StepTitle == "pipeline-execution" && step.CompletionState == CompletionState.Completed);
        var cancellationToken = TestContext.Current.CancellationToken;
        var savedGroup = await state.AcquireSectionAsync("Parameters:scope-group", cancellationToken);
        var savedSubscription = await state.AcquireSectionAsync("Parameters:scope-subscription", cancellationToken);
        var savedUnused = await state.AcquireSectionAsync("Parameters:unused", cancellationToken);
        Assert.Equal(TestResourceGroupName, Assert.Single(savedGroup.Data).Value!.GetValue<string>());
        Assert.Equal(TestSubscriptionId, Assert.Single(savedSubscription.Data).Value!.GetValue<string>());
        Assert.Empty(savedUnused.Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrictScopedDeployDoesNotCreateAMissingResourceGroup(bool hasSavedDeployment)
    {
        using var builder = CreateScopedBuilder();
        var state = hasSavedDeployment ? CreateSavedAzureDeployment() : new InMemoryDeploymentStateManager();
        var subscription = new TestSubscriptionResource(deploymentOutputs: [], resourceGroup: null, subscriptionId: TestSubscriptionId, resourceGroupLookupReturnsNotFound: true);
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: reporter, deploymentStateManager: state,
            armClientProvider: new TestArmClientProvider(new TestArmClient(subscription)));
        builder.AddBicepTemplateString("selected", "output value string = 'test'").WithSlices(builder.AddSlice("catalog"));

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Equal(hasSavedDeployment ? TestResourceGroupName : null, subscription.ResourceGroups.LastRequestedResourceGroupName);
        Assert.Equal(0, subscription.ResourceGroups.CreateOrUpdateCallCount);
        if (!hasSavedDeployment)
        {
            Assert.Contains(reporter.CompletedSteps, step => step.CompletionText.Contains(AzureEnvironmentResource.ScopedDeploymentRequiresFullDeployMessage, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Azure:ResourceGroup", "explicit-rg")]
    [InlineData("Azure:SubscriptionId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("Azure:Location", "westus2")]
    public async Task ScopedDeployRejectsConfiguredScopeThatConflictsWithStateFile(string option, string value)
    {
        var aspireHome = Path.Combine(AppContext.BaseDirectory, $"scoped-azure-state-{Guid.NewGuid():N}");
        var statePath = Path.Combine(aspireHome, "deployments", "apphost", "test.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        try
        {
            var state = new JsonObject
            {
                ["Azure:SubscriptionId"] = TestSubscriptionId,
                ["Azure:Location"] = "eastus2",
                ["Azure:ResourceGroup"] = TestResourceGroupName
            };
            await File.WriteAllTextAsync(statePath, state.ToJsonString(), TestContext.Current.CancellationToken);

            using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper, "--operation", "publish", "--step", "deploy-slice",
                "--slice", "catalog", "--environment", "Test", $"ASPIRE_HOME={aspireHome}", "AppHostSha=apphost", $"{option}={value}");
            var reporter = new TestPipelineActivityReporter(testOutputHelper);
            var subscription = new TestSubscriptionResource(deploymentOutputs: [], resourceGroup: null, subscriptionId: TestSubscriptionId, resourceGroupLookupReturnsNotFound: true);
            ConfigureTestServices(builder, activityReporter: reporter, useConfiguredDeploymentState: true,
                armClientProvider: new TestArmClientProvider(new TestArmClient(subscription)));
            builder.AddBicepTemplateString("selected", "output value string = 'test'").WithSlices(builder.AddSlice("catalog"));

            using var app = builder.Build();
            await app.RunAsync().DefaultTimeout();

            Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
            Assert.Contains(reporter.CompletedSteps, step => step.CompletionText.Contains(AzureEnvironmentResource.ScopedDeploymentRequiresFullDeployMessage, StringComparison.Ordinal));
            Assert.Equal(value, builder.Configuration[option]);
            Assert.Null(subscription.ResourceGroups.LastRequestedResourceGroupName);
            Assert.Equal(0, subscription.ResourceGroups.CreateOrUpdateCallCount);
        }
        finally
        {
            Directory.Delete(aspireHome, recursive: true);
        }
    }

    [Fact]
    public async Task ScopedContainerAppsDeployDoesNotBuildOrDeployUnselectedApps()
    {
        var state = new InMemoryDeploymentStateManager();
        using (var fullBuilder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "deploy"))
        {
            ConfigureTestServices(fullBuilder, deploymentStateManager: state, armClientProvider: new TestArmClientProvider(CreateExpressDeploymentOutputs));
            fullBuilder.AddAzureContainerAppEnvironment("env").AsExpress();
            fullBuilder.AddProject<Project>("api", launchProfileName: null).WithHttpEndpoint(targetPort: 8080);
            fullBuilder.AddProject<Project>("other", launchProfileName: null).WithHttpEndpoint(targetPort: 8080);
            using var fullApp = fullBuilder.Build();
            await fullApp.RunAsync().DefaultTimeout();
        }

        using var builder = CreateScopedBuilder();
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: reporter, deploymentStateManager: state,
            armClientProvider: new TestArmClientProvider(CreateExpressDeploymentOutputs));
        builder.AddAzureContainerAppEnvironment("env").AsExpress();
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint(targetPort: 8080)
            .WithSlices(builder.AddSlice("catalog"));
        var other = builder.AddProject<Project>("other", launchProfileName: null)
            .WithHttpEndpoint(targetPort: 8080);

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Contains("provision-api-containerapp", reporter.CreatedSteps);
        Assert.Contains("print-api-summary", reporter.CreatedSteps);
        Assert.All(reporter.CreatedSteps, step => Assert.False(step.Contains("other", StringComparison.Ordinal)));
        Assert.Empty(other.Resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
    }

    private IDistributedApplicationTestingBuilder CreateScopedBuilder() =>
        TestDistributedApplicationBuilder.Create(testOutputHelper,
            ["--operation", "publish", "--step", "deploy-slice", "--slice", "catalog"]);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ScopedDeployRequiresAnUnchangedOutOfSliceEnvironment(bool appService, bool cacheHit)
    {
        using var builder = CreateScopedBuilder();
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var provisioner = new NoOpBicepProvisioner { CanReuse = resource => resource.Name != "env" || cacheHit };
        ConfigureTestServices(builder, activityReporter: reporter, bicepProvisioner: provisioner, deploymentStateManager: CreateSavedAzureDeployment());
        var slice = builder.AddSlice("catalog");
        AzureBicepResource environment;
        if (appService)
        {
            environment = builder.AddAzureAppServiceEnvironment("env").Resource;
        }
        else
        {
            environment = builder.AddAzureContainerAppEnvironment("env").Resource;
        }
        builder.AddBicepTemplateString("selected", "param value string\noutput result string = value")
            .WithParameter("value", new BicepOutputReference("value", environment))
            .WithSlices(slice);

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        if (!cacheHit)
        {
            Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
            Assert.Empty(provisioner.ProvisionedResources);
            Assert.Contains(reporter.CompletedTasks, task => task.CompletionState == CompletionState.CompletedWithError &&
                task.CompletionMessage?.Contains(AzureEnvironmentResource.ScopedDeploymentRequiresFullDeployMessage, StringComparison.Ordinal) == true);
        }
        else
        {
            Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);
            Assert.Empty(provisioner.ProvisionedResources);
        }
    }

    [Theory]
    [InlineData("provision-azure-bicep-resources", false)]
    [InlineData("login-to-acr-registry", true)]
    [InlineData("push", true)]
    [InlineData("publish", false)]
    [InlineData("build", false)]
    [InlineData("destroy", false)]
    [InlineData("deploy", false)]
    public async Task DeployAsync_PreAcquiresOnlySelectedTokenScopes(string target, bool requiresAcr)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: target);
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var credential = new FederatedTokenCredential();
        ConfigureTestServices(builder, activityReporter: reporter, armClientProvider: CreateRegistryArmClientProvider());
        builder.Services.AddSingleton<ITokenCredentialProvider>(new TestTokenCredentialProvider(credential));
        builder.Services.AddSingleton<IAzurePrincipalProvider, DefaultAzurePrincipalProvider>();
        // Registries are deployed alongside an Azure compute environment, which supports targeted role assignments
        // and grants image pulls itself.
        builder.Services.Configure<AzureProvisioningOptions>(options => options.SupportsTargetedRoleAssignments = true);
        builder.AddAzureContainerRegistry("registry").PublishAsExisting("existing-registry", "existing-rg");
        builder.AddAzureContainerRegistry("other-registry").PublishAsExisting("other-registry", "existing-rg");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        var expected = target is "publish" or "build" or "destroy"
            ? Array.Empty<string>()
            : requiresAcr
                ? ["https://management.azure.com/.default", AcrLoginService.AcrScope, "https://graph.windows.net/.default"]
                : ["https://management.azure.com/.default", "https://graph.windows.net/.default"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), credential.Requests.Order(StringComparer.Ordinal));
        if (expected.Length > 0)
        {
            Assert.Contains(reporter.CompletedSteps, step =>
                step.StepTitle == "validate-azure-login" &&
                step.CompletionText == "Azure authentication validated successfully");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_TokenPreAcquisitionFailurePreventsProvisioning(bool cancel)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "login-to-acr-registry");
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var credential = new FederatedTokenCredential
        {
            FailingScope = cancel ? null : AcrLoginService.AcrScope,
            OnRequest = (scope, token) =>
            {
                if (cancel && scope == AcrLoginService.AcrScope)
                {
                    throw new OperationCanceledException(token);
                }
            }
        };
        var subscription = new TestSubscriptionResource([], resourceGroup: null, resourceGroupLookupReturnsNotFound: true);
        ConfigureTestServices(builder, activityReporter: reporter, armClientProvider: new TestArmClientProvider(new TestArmClient(subscription)));
        builder.Services.AddSingleton<ITokenCredentialProvider>(new TestTokenCredentialProvider(credential));
        builder.AddAzureContainerRegistry("registry");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        var environment = Assert.Single(app.Services.GetRequiredService<DistributedApplicationModel>().Resources.OfType<AzureEnvironmentResource>());
        Assert.False(environment.ProvisioningContextTask.Task.IsCompleted);
        Assert.Equal(0, subscription.ResourceGroups.CreateOrUpdateCallCount);
        var runtime = Assert.IsType<FakeContainerRuntime>(app.Services.GetRequiredService<IContainerRuntime>());
        Assert.False(runtime.WasLoginToRegistryCalled);
        Assert.Equal(0, runtime.ResolveAsyncCallCount);
        Assert.Equal(["https://management.azure.com/.default", AcrLoginService.AcrScope], credential.Requests);
        if (!cancel)
        {
            var failedStep = reporter.CompletedSteps.First(step => step.StepTitle == "validate-azure-login");
            Assert.Contains(AcrLoginService.AcrScope, failedStep.CompletionText);
        }
    }

    [Fact]
    public async Task DeployAsync_PreAcquisitionUsesSelectedTenant()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "login-to-acr-registry");
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var interactionService = new TestInteractionService();
        ConfigureTestServices(builder, activityReporter: reporter, interactionService: interactionService, armClientProvider: CreateRegistryArmClientProvider(), setDefaultProvisioningOptions: false);
        var requestedTenants = new List<string?>();
        builder.Services.AddSingleton<ITokenCredentialProvider>(sp => new TestTokenCredentialProvider(new FederatedTokenCredential
        {
            OnRequest = (_, _) => requestedTenants.Add(sp.GetRequiredService<IOptions<AzureProvisionerOptions>>().Value.TenantId)
        }));
        builder.AddAzureContainerRegistry("registry").PublishAsExisting("existing-registry", "existing-rg");

        using var app = builder.Build();
        var runTask = app.RunAsync();
        foreach (var value in new[] { s_testTenantId.ToString(), TestSubscriptionId, TestResourceGroupName, "westus2" })
        {
            var interaction = await interactionService.Interactions.Reader.ReadAsync().DefaultTimeout();
            interaction.Inputs[0].Value = value;
            interaction.CompletionTcs.SetResult(InteractionResult.Ok(interaction.Inputs));
        }
        await runTask.DefaultTimeout();

        Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Equal([s_testTenantId.ToString(), s_testTenantId.ToString()], requestedTenants);
    }

    private static IArmClientProvider CreateRegistryArmClientProvider() => new TestArmClientProvider(new Dictionary<string, object>
    {
        ["name"] = new { type = "String", value = "testregistry" },
        ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
    });

    [Theory]
    [InlineData(16, true, false)]
    [InlineData(61, false, false)]
    [InlineData(16, true, true)]
    public async Task DeployAsync_PreAcquiresTokensBeforeResourceGroupCreation(int provisioningMinutes, bool succeeds, bool automaticRegistry)
    {
        var loginStepName = automaticRegistry ? "login-to-acr-env-acr" : "login-to-acr-registry";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: loginStepName);
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var credential = new FederatedTokenCredential();
        var subscription = new TestSubscriptionResource(new Dictionary<string, object>
        {
            ["name"] = new { type = "String", value = "testregistry" },
            ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
        }, resourceGroup: null, resourceGroupLookupReturnsNotFound: true);
        subscription.ResourceGroups.OnCreateOrUpdate = () =>
        {
            Assert.Equal(
                new[] { "https://management.azure.com/.default", AcrLoginService.AcrScope, "https://graph.windows.net/.default" }.Order(StringComparer.Ordinal),
                credential.Requests.Order(StringComparer.Ordinal));
            credential.Advance(TimeSpan.FromMinutes(provisioningMinutes));
        };
        ConfigureTestServices(builder, activityReporter: reporter, armClientProvider: new TestArmClientProvider(new TestArmClient(subscription)));
        builder.Services.AddSingleton<ITokenCredentialProvider>(new TestTokenCredentialProvider(credential));
        builder.Services.AddSingleton<IAzurePrincipalProvider, DefaultAzurePrincipalProvider>();
        if (automaticRegistry)
        {
            builder.AddAzureContainerAppEnvironment("env");
        }
        else
        {
            builder.AddAzureContainerRegistry("registry");
        }
        builder.Pipeline.AddStep("request-delayed-acr-token", async context =>
        {
            await credential.GetTokenAsync(new TokenRequestContext([AcrLoginService.AcrScope]), context.CancellationToken);
        }, dependsOn: AzureEnvironmentResource.CreateProvisioningContextStepName, requiredBy: loginStepName);

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.Equal(1, subscription.ResourceGroups.CreateOrUpdateCallCount);
        if (succeeds)
        {
            Assert.Contains(reporter.CompletedSteps, step => step.StepTitle == "pipeline-execution" && step.CompletionState == CompletionState.Completed);
        }
        else
        {
            Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        }
        var runtime = Assert.IsType<FakeContainerRuntime>(app.Services.GetRequiredService<IContainerRuntime>());
        Assert.Equal(succeeds, runtime.WasLoginToRegistryCalled);
    }

    [Fact]
    public async Task DeployAsync_PrincipalAuthenticationFailurePreventsResourceGroupCreation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: AzureEnvironmentResource.CreateProvisioningContextStepName);
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var subscription = new TestSubscriptionResource([], resourceGroup: null, resourceGroupLookupReturnsNotFound: true);
        var credential = new FederatedTokenCredential { FailingScope = "https://graph.windows.net/.default" };
        ConfigureTestServices(builder, activityReporter: reporter, armClientProvider: new TestArmClientProvider(new TestArmClient(subscription)));
        builder.Services.AddSingleton<ITokenCredentialProvider>(new TestTokenCredentialProvider(credential));
        builder.Services.AddSingleton<IAzurePrincipalProvider, DefaultAzurePrincipalProvider>();
        builder.AddAzureProvisioning();
        builder.AddAzureEnvironment();

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.Equal(0, subscription.ResourceGroups.CreateOrUpdateCallCount);
        Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Equal(["https://management.azure.com/.default", "https://graph.windows.net/.default"], credential.Requests);
        Assert.Contains(reporter.CompletedSteps, step => step.CompletionText.Contains("https://graph.windows.net/.default", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeployAsync_PromptsViaInteractionService()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner(), setDefaultProvisioningOptions: false);

        // Add an Azure environment resource which will trigger the deployment prompting
        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();

        var runTask = Task.Run(app.Run);

        // Wait for the first interaction (subscription selection)
        var tenantInteraction = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Azure tenant", tenantInteraction.Title);
        Assert.False(tenantInteraction.Options!.EnableMessageMarkdown);

        Assert.Collection(tenantInteraction.Inputs,
            input =>
            {
                Assert.Equal("Tenant ID", input.Label);
                Assert.Equal(InputType.Choice, input.InputType);
                Assert.True(input.Required);
            });

        tenantInteraction.Inputs[0].Value = "87654321-4321-4321-4321-210987654321";
        tenantInteraction.CompletionTcs.SetResult(InteractionResult.Ok(tenantInteraction.Inputs));

        // Wait for the next interaction (subscription selection)
        var subscriptionInteraction = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Azure subscription", subscriptionInteraction.Title);
        Assert.False(subscriptionInteraction.Options!.EnableMessageMarkdown);

        // Verify the expected input for subscription selection (fallback to manual entry)
        Assert.Collection(subscriptionInteraction.Inputs,
            input =>
            {
                Assert.Equal("Subscription ID", input.Label);
                Assert.Equal(InputType.Choice, input.InputType);
                Assert.True(input.Required);
            });

        // Complete the subscription interaction
        subscriptionInteraction.Inputs[0].Value = "12345678-1234-1234-1234-123456789012";
        subscriptionInteraction.CompletionTcs.SetResult(InteractionResult.Ok(subscriptionInteraction.Inputs));

        // Wait for the resource group selection interaction
        var resourceGroupInteraction = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Azure resource group", resourceGroupInteraction.Title);
        Assert.False(resourceGroupInteraction.Options!.EnableMessageMarkdown);

        // Verify the expected input for resource group selection
        Assert.Collection(resourceGroupInteraction.Inputs,
            input =>
            {
                Assert.Equal("Resource group", input.Label);
                Assert.Equal(InputType.Choice, input.InputType);
                Assert.False(input.Required);
            });

        // Complete the resource group interaction with a new resource group name
        resourceGroupInteraction.Inputs[0].Value = "test-rg";
        resourceGroupInteraction.CompletionTcs.SetResult(InteractionResult.Ok(resourceGroupInteraction.Inputs));

        // Wait for the location selection interaction (only shown for new resource groups)
        var locationInteraction = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Azure location and resource group", locationInteraction.Title);
        Assert.False(locationInteraction.Options!.EnableMessageMarkdown);

        // Verify the expected input for location selection
        Assert.Collection(locationInteraction.Inputs,
            input =>
            {
                Assert.Equal("Location", input.Label);
                Assert.Equal(InputType.Choice, input.InputType);
                Assert.True(input.Required);
            });

        // Complete the location interaction
        locationInteraction.Inputs[0].Value = "westus2";
        locationInteraction.CompletionTcs.SetResult(InteractionResult.Ok(locationInteraction.Inputs));

        // Wait for the run task to complete (or timeout)
        await runTask.DefaultTimeout();
    }

    /// <summary>
    /// Verifies that deploying an application with resources that are build-only containers only builds
    /// the containers and does not attempt to push them.
    /// </summary>
    [Fact]
    public async Task DeployAsync_WithBuildOnlyContainers()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, activityReporter: mockActivityReporter);
        builder.Pipeline.DisableBuildOnlyContainerValidation();

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");

        // Add a build-only container resource
        builder.AddExecutable("exe", "exe", ".")
            .PublishAsDockerFile(c =>
            {
                c.WithDockerfileBuilder(".", dockerfileContext =>
                {
                    var dockerBuilder = dockerfileContext.Builder
                        .From("scratch");
                });

                var dockerFileAnnotation = c.Resource.Annotations.OfType<DockerfileBuildAnnotation>().Single();
                dockerFileAnnotation.HasEntrypoint = false;
            });

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert - Verify MockImageBuilder was only called to build an image and not push it
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.True(mockImageBuilder.BuildImageCalled);
        var builtImage = Assert.Single(mockImageBuilder.BuildImageResources);
        Assert.Equal("exe", builtImage.Name);
        Assert.False(mockImageBuilder.PushImageCalled);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerImageBuild)]
    public async Task DeployAsync_WithAzureStorageResourcesWorks()
    {
        // Arrange
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();

        // Add Azure Storage with blob containers and queues
        var storage = builder.AddAzureStorage("teststorage");
        storage.AddBlobContainer("container1", blobContainerName: "test-container-1");
        storage.AddBlobContainer("container2", blobContainerName: "test-container-2");
        storage.AddQueue("testqueue", queueName: "test-queue");

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that ACR login was not called given no compute resources
        Assert.False(fakeContainerRuntime.WasLoginToRegistryCalled);

        // Assert - Verify MockImageBuilder was NOT called when there are no compute resources
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.False(mockImageBuilder.BuildImageCalled);
        Assert.False(mockImageBuilder.BuildImagesCalled);
        Assert.False(mockImageBuilder.PushImageCalled);
        Assert.Empty(mockImageBuilder.BuildImageResources);
        Assert.Empty(mockImageBuilder.PushImageCalls);
    }

    [Fact]
    public async Task DeployAsync_WithContainer_Works()
    {
        // Arrange
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, activityReporter: mockActivityReporter, processRunner: mockProcessRunner, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();
        builder.AddContainer("api", "my-api-image:latest");

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated to outputs because they are
        // hoisted up for the container resource
        Assert.Equal("testregistry", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("testregistry.azurecr.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal($"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert - Verify ACR login was not called since no image was pushed
        Assert.False(fakeContainerRuntime.WasLoginToRegistryCalled);

        // Assert - Verify MockImageBuilder push method was NOT called for existing container image
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.False(mockImageBuilder.PushImageCalled);
        Assert.Empty(mockImageBuilder.PushImageCalls);
    }

    [Fact]
    public async Task DeployAsync_WithDockerfile_Works()
    {
        // Arrange
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, activityReporter: mockActivityReporter, processRunner: mockProcessRunner, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();
        var api = builder.AddDockerfile("api", "api.Dockerfile");

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated to outputs because they are
        // hoisted up for the container resource
        Assert.Equal("testregistry", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("testregistry.azurecr.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal($"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert - Verify ACR login was called using IContainerRuntime
        Assert.True(fakeContainerRuntime.WasLoginToRegistryCalled);
        Assert.Contains(fakeContainerRuntime.LoginToRegistryCalls, call =>
            call.registryServer == "testregistry.azurecr.io" &&
            call.username == "00000000-0000-0000-0000-000000000000");

        // Assert - Verify MockImageBuilder push method was called
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.True(mockImageBuilder.PushImageCalled);

        // Verify specific push call was made for the api resource
        Assert.Contains(mockImageBuilder.PushImageCalls, resource =>
            resource.Name == "api");
    }

    [Fact]
    public async Task DeployAsync_WithProjectResource_Works()
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();
        var api = builder.AddProject<Project>("api", launchProfileName: null);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated to outputs because they are
        // hoisted up for the container resource
        Assert.Equal("testregistry", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("testregistry.azurecr.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal($"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert - Verify ACR login was called using IContainerRuntime
        Assert.True(fakeContainerRuntime.WasLoginToRegistryCalled);
        Assert.Contains(fakeContainerRuntime.LoginToRegistryCalls, call =>
            call.registryServer == "testregistry.azurecr.io" &&
            call.username == "00000000-0000-0000-0000-000000000000");

        // Assert - Verify MockImageBuilder push method was called
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.True(mockImageBuilder.PushImageCalled);

        // Verify specific push call was made for the api resource
        Assert.Contains(mockImageBuilder.PushImageCalls, resource =>
            resource.Name == "api");
    }

    [Fact]
    public async Task DeployAsync_WithContainerAppExternalEndpoint_IncludesPortalLinksInSummary()
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint()
            .WithExternalHttpEndpoints()
            .WithComputeEnvironment(containerAppEnv);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        var summary = mockActivityReporter.PipelineSummary;
        Assert.NotNull(summary);
        var (containerAppSubscriptionId, containerAppResourceGroupName) = GetSubscriptionAndResourceGroup((string)containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]!);

        AssertSummaryItem(summary, "📦 Resource Group", $"[{TestResourceGroupName}]({AzurePortalUrls.GetResourceGroupUrl(TestSubscriptionId, TestResourceGroupName, s_testTenantId)})");
        AssertSummaryItem(summary, "📜 Deployments", $"[Azure Portal]({AzurePortalUrls.GetResourceGroupDeploymentsUrl(TestSubscriptionId, TestResourceGroupName, s_testTenantId)})");
        AssertSummaryItem(
            summary,
            "api",
            $"[https://api.test.westus.azurecontainerapps.io](https://api.test.westus.azurecontainerapps.io) ([Azure Portal]({AzurePortalUrls.GetResourceUrl($"/subscriptions/{containerAppSubscriptionId}/resourceGroups/{containerAppResourceGroupName}/providers/Microsoft.App/containerApps/api")}))");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithExpressPublicReferences_UsesEnvironmentDomain(bool existing)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var reporter = new TestPipelineActivityReporter(testOutputHelper);
        var resourceGroup = new TestResourceGroupResource(TestResourceGroupName, CreateExpressDeploymentOutputs);
        ConfigureTestServices(builder, armClientProvider: new TestArmClientProvider(resourceGroup), activityReporter: reporter);
        var environment = builder.AddAzureContainerAppEnvironment("env").AsExpress();
        if (existing)
        {
            environment.AsExisting(builder.AddParameter("existing-name", "shared-env"), resourceGroupParameter: null);
        }
        var api = builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var web = builder.AddProject<Project>("web", launchProfileName: null)
            .WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints()
            .WithReference(api);

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        Assert.NotEqual(CompletionState.CompletedWithError, reporter.ResultCompletionState);

        // The consumer takes the environment's default domain, not an output from the producing app.
        var envResource = Assert.IsAssignableFrom<AzureBicepResource>(environment.Resource);
        var apiTarget = Assert.IsAssignableFrom<AzureBicepResource>(api.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        var webTarget = Assert.IsAssignableFrom<AzureBicepResource>(web.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        var reference = Assert.Single(webTarget.Parameters,
            parameter => parameter.Value is BicepOutputReference output
                && output.Name == "AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"
                && output.Resource == envResource);
        var parameters = JsonNode.Parse(resourceGroup.Deployments.Content!.Properties.Parameters.ToString())!;
        Assert.Equal("salmonisland-e9e6a567.westus3.azurecontainerapps.io", parameters[reference.Key]!["value"]!.GetValue<string>());
        Assert.DoesNotContain(webTarget.Parameters.Values.OfType<BicepOutputReference>(), output => output.Resource == apiTarget);

        AssertSummaryItem(reporter.PipelineSummary!, "api",
            $"[https://api.salmonisland-e9e6a567.westus3.azurecontainerapps.io](https://api.salmonisland-e9e6a567.westus3.azurecontainerapps.io) ([Azure Portal]({AzurePortalUrls.GetResourceUrl(GetTestResourceId("/providers/Microsoft.App/containerApps/api"))}))");
        AssertSummaryItem(reporter.PipelineSummary!, "web",
            $"[https://web.salmonisland-e9e6a567.westus3.azurecontainerapps.io](https://web.salmonisland-e9e6a567.westus3.azurecontainerapps.io) ([Azure Portal]({AzurePortalUrls.GetResourceUrl(GetTestResourceId("/providers/Microsoft.App/containerApps/web"))}))");
    }

    private static Dictionary<string, object> CreateExpressDeploymentOutputs(string deploymentName) =>
        deploymentName switch
        {
            string name when name.StartsWith("env-acr", StringComparison.Ordinal) => new()
            {
                ["name"] = new { type = "String", value = "testregistry" },
                ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
            },
            string name when name.StartsWith("env", StringComparison.Ordinal) => new()
            {
                ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "salmonisland-e9e6a567.westus3.azurecontainerapps.io" },
                ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.App/managedEnvironments/shared-env") }
            },
            _ => []
        };

    [Fact]
    public async Task DeployAsync_WithAppServiceExternalEndpoint_IncludesPortalLinksInSummary()
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_WEBSITE_CONTRIBUTOR_MANAGED_IDENTITY_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-website-identity" },
                    ["AZURE_WEBSITE_CONTRIBUTOR_MANAGED_IDENTITY_PRINCIPAL_ID"] = new { type = "String", value = "test-website-principal-id" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_CLIENT_ID"] = new { type = "String", value = "test-client-id" },
                    ["planId"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.Web/serverfarms/testplan" },
                    ["webSiteSuffix"] = new { type = "String", value = "website123" },
                    ["AZURE_APP_SERVICE_DASHBOARD_URI"] = new { type = "String", value = "https://infra-aspiredashboard-test.azurewebsites.net" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        var appServiceEnv = builder.AddAzureAppServiceEnvironment("env");
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint()
            .WithExternalHttpEndpoints()
            .WithComputeEnvironment(appServiceEnv);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        var summary = mockActivityReporter.PipelineSummary;
        Assert.NotNull(summary);
        var webSiteSuffix = Assert.IsType<string>(appServiceEnv.Resource.Outputs["webSiteSuffix"]);
        var websiteName = $"api-{webSiteSuffix}";
        var (planSubscriptionId, planResourceGroupName) = GetSubscriptionAndResourceGroup((string)appServiceEnv.Resource.Outputs["planId"]!);

        AssertSummaryItem(summary, "📜 Deployments", $"[Azure Portal]({AzurePortalUrls.GetResourceGroupDeploymentsUrl(TestSubscriptionId, TestResourceGroupName, s_testTenantId)})");
        AssertSummaryItem(
            summary,
            "api",
            $"[https://{websiteName}.azurewebsites.net](https://{websiteName}.azurewebsites.net) ([Azure Portal]({AzurePortalUrls.GetResourceUrl($"/subscriptions/{planSubscriptionId}/resourceGroups/{planResourceGroupName}/providers/Microsoft.Web/sites/{websiteName}")}))");
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("diagnostics")]
    public async Task DeployAsync_WithMultipleComputeEnvironments_Works(string step)
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: step);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("aca-env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "acaregistry" },
                    ["loginServer"] = new { type = "String", value = "acaregistry.azurecr.io" }
                },
                string name when name.StartsWith("aca-env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "acaregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "acaregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/aca-identity") },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_CLIENT_ID"] = new { type = "String", value = "aca-client-id" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "aca.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.App/managedEnvironments/acaenv") }
                },
                string name when name.StartsWith("aas-env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "aasregistry" },
                    ["loginServer"] = new { type = "String", value = "aasregistry.azurecr.io" }
                },
                string name when name.StartsWith("aas-env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "aasregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "aasregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/aas-identity") },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_CLIENT_ID"] = new { type = "String", value = "aas-client-id" },
                    ["AZURE_WEBSITE_CONTRIBUTOR_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/aas-website-identity") },
                    ["AZURE_WEBSITE_CONTRIBUTOR_MANAGED_IDENTITY_PRINCIPAL_ID"] = new { type = "String", value = "aas-website-principal-id" },
                    ["webSiteSuffix"] = new { type = "String", value = ".azurewebsites.net" },
                    ["planId"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.Web/serverfarms/aasplan") },
                    ["AZURE_APP_SERVICE_DASHBOARD_URI"] = new { type = "String", value = "https://infra-aspiredashboard-test.azurewebsites.net" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        var acaEnv = builder.AddAzureContainerAppEnvironment("aca-env");
        var aasEnv = builder.AddAzureAppServiceEnvironment("aas-env");
        var azureEnv = builder.AddAzureEnvironment();

        var storage = builder.AddAzureStorage("storage");
        storage.AddBlobContainer("mycontainer1", blobContainerName: "test-container-1");
        storage.AddBlobContainer("mycontainer2", blobContainerName: "test-container-2");
        storage.AddQueue("myqueue", queueName: "my-queue");

        builder.AddRedis("cache").WithComputeEnvironment(acaEnv);
        var apiService = builder.AddProject<Project>("api-service", launchProfileName: null).WithComputeEnvironment(aasEnv);
        var pythonApp = builder.AddDockerfile("python-app", "python-app.Dockerfile").WithComputeEnvironment(acaEnv);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        if (step == "diagnostics")
        {
            // In diagnostics mode, just verify logs match snapshot
            var logs = mockActivityReporter.LoggedMessages
                            .Where(s => s.StepTitle == "diagnostics")
                            .Select(s => s.Message)
                            .ToList();

            await Verify(logs);
            return;
        }

        // Assert ACA environment outputs are properly set
        Assert.Equal("acaregistry", acaEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("acaregistry.azurecr.io", acaEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/aca-identity"), acaEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("aca.westus.azurecontainerapps.io", acaEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.App/managedEnvironments/acaenv"), acaEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert AAS environment outputs are properly set
        Assert.Equal("aasregistry", aasEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("aasregistry.azurecr.io", aasEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/aas-identity"), aasEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.Web/serverfarms/aasplan"), aasEnv.Resource.Outputs["planId"]);
        Assert.Equal("aas-client-id", aasEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_CLIENT_ID"]);

        // Assert - Verify ACR login was called using IContainerRuntime for both registries
        Assert.True(fakeContainerRuntime.WasLoginToRegistryCalled);
        Assert.Contains(fakeContainerRuntime.LoginToRegistryCalls, call =>
            call.registryServer == "acaregistry.azurecr.io" &&
            call.username == "00000000-0000-0000-0000-000000000000");
        Assert.Contains(fakeContainerRuntime.LoginToRegistryCalls, call =>
            call.registryServer == "aasregistry.azurecr.io" &&
            call.username == "00000000-0000-0000-0000-000000000000");

        // Assert - Verify MockImageBuilder push method was called for multiple registries
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.True(mockImageBuilder.PushImageCalled);

        // Verify push calls were made for both resources
        Assert.Contains(mockImageBuilder.PushImageCalls, resource =>
            resource.Name == "api-service");
        Assert.Contains(mockImageBuilder.PushImageCalls, resource =>
            resource.Name == "python-app");

        // Verify that redis (existing container) was not pushed
        Assert.DoesNotContain(mockImageBuilder.PushImageCalls, resource => resource.Name == "cache");
    }

    [Fact]
    public async Task Diagnostics_CrossScopeAcrPullRoleModulesPrecedeTargetedWorkloadProvisioning()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "diagnostics");
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: mockActivityReporter);

        var acaRegistry = builder.AddAzureContainerRegistry("aca-registry")
            .PublishAsExisting("acaregistry", "shared-registry-rg");
        var aasRegistry = builder.AddAzureContainerRegistry("aas-registry")
            .PublishAsExisting("aasregistry", "shared-registry-rg");
        var acaEnv = builder.AddAzureContainerAppEnvironment("aca-env")
            .WithAzureContainerRegistry(acaRegistry);
        var aasEnv = builder.AddAzureAppServiceEnvironment("aas-env")
            .WithAzureContainerRegistry(aasRegistry);

        builder.AddRedis("cache").WithComputeEnvironment(acaEnv);
        builder.AddProject<Project>("api-service", launchProfileName: null).WithComputeEnvironment(aasEnv);
        builder.AddDockerfile("python-app", "python-app.Dockerfile").WithComputeEnvironment(acaEnv);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        var diagnostics = string.Join(
            Environment.NewLine,
            mockActivityReporter.LoggedMessages
                .Where(message => message.StepTitle == "diagnostics")
                .Select(message => message.Message));

        // Target diagnostics are emitted as:
        //   If targeting 'deploy-api-service':
        //     Direct dependencies: ...
        //     Execution order:
        //       [0] ...
        // Snapshot only the relevant target sections so unrelated pipeline changes do not create churn.
        static string GetTargetSection(string diagnostics, string target)
        {
            var marker = $"If targeting '{target}':";
            var start = diagnostics.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Diagnostics did not contain the '{target}' target.");

            var end = diagnostics.IndexOf($"{Environment.NewLine}{Environment.NewLine}If targeting '", start + marker.Length, StringComparison.Ordinal);
            return end >= 0 ? diagnostics[start..end] : diagnostics[start..];
        }

        await Verify(new
        {
            ApiService = GetTargetSection(diagnostics, "deploy-api-service"),
            Cache = GetTargetSection(diagnostics, "deploy-cache"),
            PythonApp = GetTargetSection(diagnostics, "deploy-python-app")
        });
    }

    [Fact]
    public async Task DeployAsync_WithUnresolvedParameters_PromptsForParameterValues()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());

        // Add a parameter that will be unresolved
        var param = builder.AddParameter("unresolved-test-param");
        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        var runTask = Task.Run(app.Run);

        // Wait for the parameter inputs interaction (no notification in publish mode)
        var parameterInputs = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Set unresolved parameters", parameterInputs.Title);

        // Verify the parameter input (should not include save to secrets option in publish mode)
        Assert.Collection(parameterInputs.Inputs,
            input =>
            {
                Assert.Equal("unresolved-test-param", input.Label);
                Assert.Equal(InputType.Text, input.InputType);
                Assert.Equal("Enter value for unresolved-test-param", input.Placeholder);
            });

        // Complete the parameter inputs interaction
        parameterInputs.Inputs[0].Value = "resolved-test-value";
        parameterInputs.CompletionTcs.SetResult(InteractionResult.Ok(parameterInputs.Inputs));

        // Wait for the run task to complete (or timeout)
        await runTask.DefaultTimeout();

        var setValue = await param.Resource.GetValueAsync(default);
        Assert.Equal("resolved-test-value", setValue);
    }

    [Fact]
    public async Task DeployAsync_WithResolvedParameters_SkipsPrompting()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());
        builder.Configuration["Parameters:test-param-2"] = "resolved-value-2";

        // Add a parameter with a resolved value
        var param = builder.AddParameter("test-param", () => "resolved-value");
        var secondParam = builder.AddParameter("test-param-2");
        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        Assert.Equal(0, testInteractionService.Interactions.Reader.Count);
    }

    [Fact]
    public async Task DeployAsync_WithCustomInputGeneratorParameter_RespectsInputGenerator()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());

        // Add a parameter with a custom input generator
        var param = builder.AddParameter("custom-param")
            .WithCustomInput(p => new InteractionInput
            {
                Name = p.Name,
                InputType = InputType.Number,
                Label = "Custom Port Number",
                Description = "Enter a custom port number for the service",
                EnableDescriptionMarkdown = false,
                Placeholder = "8080"
            });
        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        var runTask = Task.Run(app.Run);

        // Wait for the parameter inputs interaction (no notification in publish mode)
        var parameterInputs = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Set unresolved parameters", parameterInputs.Title);

        // Verify the custom input generator is respected (should not include save to secrets option in publish mode)
        Assert.Collection(parameterInputs.Inputs,
            input =>
            {
                Assert.Equal("custom-param", input.Name);
                Assert.Equal("Custom Port Number", input.Label);
                Assert.Equal("Enter a custom port number for the service", input.Description);
                Assert.Equal(InputType.Number, input.InputType);
                Assert.Equal("8080", input.Placeholder);
                Assert.False(input.EnableDescriptionMarkdown);
            });

        // Complete the parameter inputs interaction
        parameterInputs.Inputs[0].Value = "9090";
        parameterInputs.CompletionTcs.SetResult(InteractionResult.Ok(parameterInputs.Inputs));

        // Wait for the run task to complete (or timeout)
        await runTask.DefaultTimeout();

        var setValue = await param.Resource.GetValueAsync(default);
        Assert.Equal("9090", setValue);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerImageBuild)]
    public async Task DeployAsync_WithSingleRedisCache_CallsDeployingComputeResources()
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();

        // Add a single Redis cache resource which is a compute resource
        builder.AddRedis("cache").WithComputeEnvironment(containerAppEnv);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated
        Assert.Equal("testregistry", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("testregistry.azurecr.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal($"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert that compute resources deployment logic was triggered (Redis doesn't require image build/push)
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.False(mockImageBuilder.BuildImageCalled);
        Assert.False(mockImageBuilder.PushImageCalled);

        // Assert that ACR login was not called since Redis uses existing container image
        Assert.False(fakeContainerRuntime.WasLoginToRegistryCalled);

        // Assert that deploying steps executed
        Assert.Contains("provision-cache-containerapp", mockActivityReporter.CreatedSteps);
    }

    [Fact]
    public async Task DeployAsync_WithOnlyAzureResources_PrintsDashboardUrl()
    {
        // Arrange
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env-acr") => new Dictionary<string, object>
                {
                    ["name"] = new { type = "String", value = "testregistry" },
                    ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
                },
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                    ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.App/managedEnvironments/testenv") }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();

        // Add only Azure resources (no compute resources)
        var storage = builder.AddAzureStorage("teststorage");
        storage.AddBlobContainer("container1", blobContainerName: "test-container-1");

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.App/managedEnvironments/testenv"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert that no compute resources were deployed (no image build/push)
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.False(mockImageBuilder.BuildImageCalled);
        Assert.False(mockImageBuilder.PushImageCalled);

        // Assert that ACR login was not called since only Azure resources exist
        Assert.False(fakeContainerRuntime.WasLoginToRegistryCalled);

        // Assert that the completion request was called
        Assert.True(mockActivityReporter.CompletePublishCalled);
    }

    [Fact]
    public async Task DeployAsync_WithGeneratedParameters_DoesNotPromptsForParameterValues()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());

        // Add a parameter with GenerateParameterDefault (like Redis password)
        var redis = builder.AddRedis("cache");
        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        Assert.Equal(0, testInteractionService.Interactions.Reader.Count);
    }

    [Fact]
    public async Task DeployAsync_WithParametersInEnvironmentVariables_DiscoversAndPromptsForParameters()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());

        // Create a parameter that will be referenced in environment variables but not added to the model
        var dependentParam = new ParameterResource("dependent-param", p => throw new MissingParameterValueException("Should be prompted"), secret: false);

        // Create a container that references the parameter in its environment variables
        var container = builder.AddContainer("test-container", "test-image")
            .WithEnvironment("DEPENDENT_VALUE", dependentParam);

        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        var runTask = Task.Run(app.Run);

        // Wait for the parameter inputs interaction (no notification in publish mode)
        var parameterInputs = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Set unresolved parameters", parameterInputs.Title);

        // Verify the dependent parameter is discovered and prompted for (should not include save to secrets option in publish mode)
        Assert.Collection(parameterInputs.Inputs,
            input =>
            {
                Assert.Equal("dependent-param", input.Label);
                Assert.Equal(InputType.Text, input.InputType);
                Assert.Equal("Enter value for dependent-param", input.Placeholder);
            });

        // Complete the parameter inputs interaction
        parameterInputs.Inputs[0].Value = "discovered-param-value";
        parameterInputs.CompletionTcs.SetResult(InteractionResult.Ok(parameterInputs.Inputs));

        // Wait for the run task to complete (or timeout)
        await runTask.DefaultTimeout();

        var setValue = await dependentParam.GetValueAsync(default);
        Assert.Equal("discovered-param-value", setValue);
    }

    [Fact]
    public async Task DeployAsync_WithParametersInArguments_DiscoversAndPromptsForParameters()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner());

        // Create a parameter that will be referenced in command line arguments but not added to the model
        var portParam = new ParameterResource("app-port", p => throw new MissingParameterValueException("Should be prompted"), secret: false);

        // Create a container that references the parameter in its command line arguments
        var container = builder.AddContainer("test-container", "test-image")
            .WithArgs("--port", portParam, "--verbose");

        builder.AddAzureProvisioning();

        // Act
        using var app = builder.Build();
        var runTask = Task.Run(app.Run);

        // Wait for the parameter inputs interaction (no notification in publish mode)
        var parameterInputs = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal("Set unresolved parameters", parameterInputs.Title);

        // Verify the dependent parameter is discovered and prompted for (should not include save to secrets option in publish mode)
        Assert.Collection(parameterInputs.Inputs,
            input =>
            {
                Assert.Equal("app-port", input.Label);
                Assert.Equal(InputType.Text, input.InputType);
                Assert.Equal("Enter value for app-port", input.Placeholder);
            });

        // Complete the parameter inputs interaction
        parameterInputs.Inputs[0].Value = "8080";
        parameterInputs.CompletionTcs.SetResult(InteractionResult.Ok(parameterInputs.Inputs));

        // Wait for the run task to complete (or timeout)
        await runTask.DefaultTimeout();

        var setValue = await portParam.GetValueAsync(default);
        Assert.Equal("8080", setValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithAzureFunctionsProject_Works(bool useV2)
    {
        // Arrange
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var deploymentOutputsProvider = (string deploymentName) => deploymentName switch
        {
            string name when name.StartsWith("env-acr") => new Dictionary<string, object>
            {
                ["name"] = new { type = "String", value = "testregistry" },
                ["loginServer"] = new { type = "String", value = "testregistry.azurecr.io" }
            },
            string name when name.StartsWith("env") => new Dictionary<string, object>
            {
                ["name"] = new { type = "String", value = "env" },
                ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = new { type = "String", value = "test.westus.azurecontainerapps.io" },
                ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = new { type = "String", value = $"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv" }
            },
            string name when name.StartsWith("funcstorage") => new Dictionary<string, object>
            {
                ["name"] = new { type = "String", value = "testfuncstorage" },
                ["blobEndpoint"] = new { type = "String", value = "https://testfuncstorage.blob.core.windows.net/" },
                ["dataLakeEndpoint"] = new { type = "String", value = "https://testfuncstorage.dfs.core.windows.net/" },
                ["queueEndpoint"] = new { type = "String", value = "https://testfuncstorage.queue.core.windows.net/" },
                ["tableEndpoint"] = new { type = "String", value = "https://testfuncstorage.table.core.windows.net/" }
            },
            string name when name.StartsWith("hoststorage") => new Dictionary<string, object>
            {
                ["name"] = new { type = "String", value = "testhoststorage" },
                ["blobEndpoint"] = new { type = "String", value = "https://testhoststorage.blob.core.windows.net/" },
                ["dataLakeEndpoint"] = new { type = "String", value = "https://testfuncstorage.dfs.core.windows.net/" },
                ["queueEndpoint"] = new { type = "String", value = "https://testhoststorage.queue.core.windows.net/" },
                ["tableEndpoint"] = new { type = "String", value = "https://testhoststorage.table.core.windows.net/" }
            },
            string name when name.StartsWith("funcapp-identity") => new Dictionary<string, object>
            {
                ["id"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/funcapp-identity") },
                ["clientId"] = new { type = "String", value = "funcapp-client-id" },
                ["principalId"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
            },
            string name when name.StartsWith("funcapp-containerapp") => new Dictionary<string, object>
            {
                ["id"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.App/containerApps/funcapp") },
                ["name"] = new { type = "String", value = "funcapp" },
                ["fqdn"] = new { type = "String", value = "funcapp.azurecontainerapps.io" },
                ["environmentId"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.App/managedEnvironments/env") }
            },
            string name when name.StartsWith("funcapp") => new Dictionary<string, object>
            {
                ["identity_id"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                ["identity_clientId"] = new { type = "String", value = "test-client-id" }
            },
            _ => []
        };

        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var armClientProvider = ProvisioningTestHelpers.CreateArmClientProvider(deploymentOutputsProvider);
        ConfigureTestServices(builder, armClientProvider: armClientProvider, activityReporter: mockActivityReporter, processRunner: mockProcessRunner, containerRuntime: fakeContainerRuntime);

        var containerAppEnv = builder.AddAzureContainerAppEnvironment("env");
        var azureEnv = builder.AddAzureEnvironment();

        // Add Azure Storage for the Functions project
        var storage = builder.AddAzureStorage("funcstorage");
        var hostStorage = builder.AddAzureStorage("hoststorage");
        var blobs = storage.AddBlobs("blobs");
        IResourceBuilder<IResource> funcApp = useV2
            ? builder.AddDotnetAzureFunction("funcapp", AzureFunctionsTestHelpers.CreateProject(workspace.Path))
                .WithReference(blobs)
                .WithHostStorage(hostStorage)
            : builder.AddAzureFunctionsProject<TestFunctionsProject>("funcapp")
                .WithReference(blobs)
                .WithHostStorage(hostStorage);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Assert that publish completed without errors
        Assert.NotEqual(CompletionState.CompletedWithError, mockActivityReporter.ResultCompletionState);

        // Assert that container environment outputs are propagated
        Assert.Equal("testregistry", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_NAME"]);
        Assert.Equal("testregistry.azurecr.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_ENDPOINT"]);
        Assert.Equal(GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity"), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"]);
        Assert.Equal("test.westus.azurecontainerapps.io", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal($"/subscriptions/{TestSubscriptionId}/resourceGroups/{TestResourceGroupName}/providers/Microsoft.App/managedEnvironments/testenv", containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);

        // Assert that funcapp outputs are propagated
        var funcAppDeployment = Assert.IsAssignableFrom<AzureProvisioningResource>(funcApp.Resource.GetDeploymentTargetAnnotation()?.DeploymentTarget);
        Assert.NotNull(funcAppDeployment);
        Assert.Equal(await ((BicepOutputReference)funcAppDeployment.Parameters["env_outputs_azure_container_apps_environment_default_domain"]!).GetValueAsync(), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"]);
        Assert.Equal(await ((BicepOutputReference)funcAppDeployment.Parameters["env_outputs_azure_container_apps_environment_id"]!).GetValueAsync(), containerAppEnv.Resource.Outputs["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"]);
        Assert.Equal("https://testfuncstorage.blob.core.windows.net/", await ((BicepOutputReference)funcAppDeployment.Parameters["funcstorage_outputs_blobendpoint"]!).GetValueAsync());
        Assert.Equal("https://testhoststorage.blob.core.windows.net/", await ((BicepOutputReference)funcAppDeployment.Parameters["hoststorage_outputs_blobendpoint"]!).GetValueAsync());

        // Assert - Verify ACR login was called using IContainerRuntime since Functions image needs to be built and pushed
        Assert.True(fakeContainerRuntime.WasLoginToRegistryCalled);
        Assert.Contains(fakeContainerRuntime.LoginToRegistryCalls, call =>
            call.registryServer == "testregistry.azurecr.io" &&
            call.username == "00000000-0000-0000-0000-000000000000");

        // Assert - Verify MockImageBuilder push method was called
        var mockImageBuilder = app.Services.GetRequiredService<IResourceContainerImageManager>() as MockImageBuilder;
        Assert.NotNull(mockImageBuilder);
        Assert.True(mockImageBuilder.PushImageCalled);

        // Verify specific push call was made for the funcapp resource
        Assert.Contains(mockImageBuilder.PushImageCalls, resource =>
            resource.Name == "funcapp");
    }

    [Theory]
    [InlineData("deploy-api")]
    [InlineData("diagnostics")]
    public async Task DeployAsync_WithAzureResourceDependencies_DoesNotHang(string step)
    {
        // Arrange - Recreate scenario similar to the issue where a compute resource references a KeyVault secret
        // This tests that Bicep resources properly depend on referenced Azure resources to avoid hangs during deployment
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: step);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var armClientProvider = new TestArmClientProvider(deploymentName =>
        {
            return deploymentName switch
            {
                string name when name.StartsWith("env") => new Dictionary<string, object>
                {
                    ["AZURE_CONTAINER_REGISTRY_NAME"] = new { type = "String", value = "testregistry" },
                    ["AZURE_CONTAINER_REGISTRY_ENDPOINT"] = new { type = "String", value = "testregistry.azurecr.io" },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.ManagedIdentity/userAssignedIdentities/test-identity") },
                    ["planId"] = new { type = "String", value = GetTestResourceId("/providers/Microsoft.Web/serverfarms/testplan") },
                    ["AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_CLIENT_ID"] = new { type = "String", value = "test-client-id" }
                },
                string name when name.StartsWith("kv") => new Dictionary<string, object>
                {
                    ["vaultUri"] = new { type = "String", value = "https://testkv.vault.azure.net/" }
                },
                _ => []
            };
        });
        ConfigureTestServices(builder, armClientProvider: armClientProvider, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        // Set up the scenario from the issue: AppService environment with a compute resource that references a KeyVault secret
        builder.AddAzureAppServiceEnvironment("env");

        var keyVault = builder.AddAzureKeyVault("kv");
        var secret = keyVault.GetSecret("test-secret");

        // Add a compute resource that references the KeyVault secret
        // This creates a dependency: api -> secret -> keyVault
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint()
            .WithExternalHttpEndpoints()
            .WithEnvironment("SECRET_VALUE", secret);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        if (step == "diagnostics")
        {
            // In diagnostics mode, verify the deployment graph shows correct dependencies
            var logs = mockActivityReporter.LoggedMessages
                            .Where(s => s.StepTitle == "diagnostics")
                            .Select(s => s.Message)
                            .ToList();

            // Verify that diagnostics complete without hanging (test will timeout if there's a hang)
            Assert.NotEmpty(logs);

            // Use Verify to snapshot the diagnostic output showing the dependency graph
            await Verify(logs);
            return;
        }

        // In deploy mode, verify that deployment completes without hanging
        // The key verification is that the provision-api-website step depends on provision-kv
        // which is shown in the diagnostics output above (line 101 in the snapshot)
        // Just verify the test completed without timing out, which proves no hang occurred
    }

    [Fact]
    public async Task DeployAsync_WithRedisAccessKeyAuthentication_CreatesCorrectDependencies()
    {
        // Arrange - Test that Redis with AccessKeyAuthentication creates proper dependencies
        // This recreates the scenario from issue #12801 where Redis writes a secret to KeyVault
        // and a website references that secret
        var mockProcessRunner = new MockProcessRunner();
        var fakeContainerRuntime = new FakeContainerRuntime();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "diagnostics");
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, processRunner: mockProcessRunner, activityReporter: mockActivityReporter, containerRuntime: fakeContainerRuntime);

        // Set up the scenario: AppService environment with Redis using access key authentication
        // and a compute resource that references the Redis cache
        builder.AddAzureAppServiceEnvironment("env");

        var cache = builder.AddAzureManagedRedis("cache")
            .WithAccessKeyAuthentication();

        var azpg = builder.AddAzurePostgresFlexibleServer("pg")
                          .WithPasswordAuthentication()
                          .AddDatabase("db");

        var cosmos = builder.AddAzureCosmosDB("cosmos")
                            .WithAccessKeyAuthentication()
                            .AddCosmosDatabase("cdb");

        // Add a compute resource that references the Redis cache
        // This creates dependencies: api -> cache secret -> keyVault
        // The cache secret is owned by cache, so api should depend on cache being fully provisioned
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint()
            .WithExternalHttpEndpoints()
            .WithReference(cache)
            .WithReference(azpg)
            .WithReference(cosmos);

        // Act
        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // In diagnostics mode, verify the deployment graph shows correct dependencies
        var logs = mockActivityReporter.LoggedMessages
                        .Where(s => s.StepTitle == "diagnostics")
                        .Select(s => s.Message)
                        .ToList();

        // Verify that diagnostics complete without hanging (test will timeout if there's a hang)
        Assert.NotEmpty(logs);

        // Use Verify to snapshot the diagnostic output showing the dependency graph
        // The key assertion is that provision-api-website depends on provision-cache
        // because the Redis resource writes the secret that the API consumes
        await Verify(logs);
    }

    [Fact]
    public async Task DeployAsync_WithFoundryAndAzureContainerApps_CreatesCorrectDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "diagnostics");
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: mockActivityReporter);

        var foundryProject = builder.AddFoundry("foundry")
            .AddProject("foundry-project");
        var acaEnv = builder.AddAzureContainerAppEnvironment("aca-env");

        builder.AddProject<Project>("agent", launchProfileName: null)
            .AsHostedAgent(foundryProject, HostedAgentProtocol.Responses, "2.0.0");

        builder.AddProject<Project>("api", launchProfileName: null)
            .WithExternalHttpEndpoints()
            .WithComputeEnvironment(acaEnv);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        var logs = mockActivityReporter.LoggedMessages
            .Where(s => s.StepTitle == "diagnostics")
            .Select(s => s.Message)
            .ToList();

        await Verify(logs);
    }

    [Fact]
    public async Task DeployAsync_WithPrivateEndpoints_CreatesCorrectDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: "diagnostics");
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        ConfigureTestServices(builder, activityReporter: mockActivityReporter);

        builder.AddAzureContainerAppEnvironment("env");

        var vnet = builder.AddAzureVirtualNetwork("vnet");
        var peSubnet = vnet.AddSubnet("pe-subnet", "10.0.3.0/24");

        var sql = builder.AddAzureSqlServer("sql");

        var cosmos = builder.AddAzureCosmosDB("cosmos");

        peSubnet.AddPrivateEndpoint(sql);
        peSubnet.AddPrivateEndpoint(cosmos);

        // Add a compute resource that references the SQL server and Cosmos DB
        builder.AddProject<Project>("api", launchProfileName: null)
            .WithHttpEndpoint()
            .WithExternalHttpEndpoints()
            .WithReference(sql)
            .WithReference(cosmos);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // In diagnostics mode, verify the deployment graph shows correct dependencies
        var logs = mockActivityReporter.LoggedMessages
                        .Where(s => s.StepTitle == "diagnostics")
                        .Select(s => s.Message)
                        .ToList();

        // Verify that diagnostics complete without hanging (test will timeout if there's a hang)
        Assert.NotEmpty(logs);

        // Use Verify to snapshot the diagnostic output showing the dependency graph
        // The key assertion is that provision-api-website depends on provision-cache
        // because the Redis resource writes the secret that the API consumes
        await Verify(logs);
    }

    [Fact]
    public async Task DeployAsync_WithAzureResourcesAndNoEnvironment_Fails()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);

        ConfigureTestServices(builder, bicepProvisioner: new NoOpBicepProvisioner(), activityReporter: mockActivityReporter);
        builder.Services.AddSingleton<IBicepProvisioner, BicepProvisioner>();
        builder.Services.AddSingleton(_ => ProvisioningTestHelpers.CreateBicepCompiler());

        builder.AddAzureSqlServer("sql").AddDatabase("db");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        var logs = mockActivityReporter.LoggedMessages
                .Where(m => m.LogLevel >= LogLevel.Error)
                .Select(s => s.Message)
                .ToList();

        await Verify(logs);
    }

    [Fact]
    public async Task DeployAsync_WithRequestFailedException_DoesNotIncludeVerboseHttpDetails()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);

        ConfigureTestServices(builder, bicepProvisioner: new FailingBicepProvisioner(), activityReporter: mockActivityReporter);

        builder.AddAzureEnvironment();
        builder.AddAzureSqlServer("sql").AddDatabase("db");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        // Collect all error-level messages from the pipeline activity reporter
        var errorLogs = mockActivityReporter.LoggedMessages
                .Where(m => m.LogLevel >= LogLevel.Error)
                .Select(s => s.Message)
                .ToList();

        // Collect all completed step/task messages
        var completedStepMessages = mockActivityReporter.CompletedSteps
                .Where(s => s.CompletionState == CompletionState.CompletedWithError)
                .Select(s => s.CompletionText)
                .ToList();

        var completedTaskMessages = mockActivityReporter.CompletedTasks
                .Where(t => t.CompletionState == CompletionState.CompletedWithError)
                .Select(t => t.CompletionMessage ?? t.TaskStatusText)
                .ToList();

        var allMessages = errorLogs.Concat(completedStepMessages).Concat(completedTaskMessages).ToList();

        Assert.NotEmpty(allMessages);

        await Verify(allMessages);
    }

    private static void AssertSummaryItem(IReadOnlyList<PipelineSummaryItem> summary, string key, string value)
    {
        var item = Assert.Single(summary, item => item.Key == key);
        Assert.Equal(value, item.Value);
        Assert.True(item.EnableMarkdown);
    }

    private static (string SubscriptionId, string ResourceGroupName) GetSubscriptionAndResourceGroup(string resourceId)
    {
        var resourceIdentifier = new ResourceIdentifier(resourceId);
        var subscriptionId = resourceIdentifier.SubscriptionId;
        var resourceGroupName = resourceIdentifier.ResourceGroupName;

        return (subscriptionId, resourceGroupName) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => (subscriptionId, resourceGroupName),
            _ => throw new InvalidOperationException($"Resource id '{resourceId}' does not contain both subscription and resource group segments.")
        };
    }

    private static void ConfigureTestServices(IDistributedApplicationTestingBuilder builder,
        IInteractionService? interactionService = null,
        IBicepProvisioner? bicepProvisioner = null,
        IArmClientProvider? armClientProvider = null,
        MockProcessRunner? processRunner = null,
        IPipelineActivityReporter? activityReporter = null,
        IContainerRuntime? containerRuntime = null,
        IDeploymentStateManager? deploymentStateManager = null,
        bool setDefaultProvisioningOptions = true,
        bool useConfiguredDeploymentState = false)
    {
        var options = setDefaultProvisioningOptions ? ProvisioningTestHelpers.CreateOptions() : ProvisioningTestHelpers.CreateOptions(null, null, null);
        var environment = ProvisioningTestHelpers.CreateEnvironment();

        armClientProvider ??= ProvisioningTestHelpers.CreateArmClientProvider();
        var azurePrincipalProvider = ProvisioningTestHelpers.CreateAzurePrincipalProvider();
        var tokenCredentialProvider = ProvisioningTestHelpers.CreateTokenCredentialProvider();
        builder.Services.AddSingleton(armClientProvider);
        builder.Services.AddSingleton(azurePrincipalProvider);
        builder.Services.AddSingleton(tokenCredentialProvider);
        if (!useConfiguredDeploymentState)
        {
            builder.Services.AddSingleton(environment);
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton<IDeploymentStateManager>(deploymentStateManager ?? new NoOpDeploymentStateManager());
        }
        if (interactionService is not null)
        {
            builder.Services.AddSingleton(interactionService);
        }
        if (activityReporter is not null)
        {
            builder.Services.AddSingleton(activityReporter);
        }
        builder.Services.AddSingleton<IProvisioningContextProvider, PublishModeProvisioningContextProvider>();
        if (bicepProvisioner is not null)
        {
            builder.Services.AddSingleton(bicepProvisioner);
        }
        builder.Services.AddSingleton(_ => ProvisioningTestHelpers.CreateBicepCompiler());
        builder.Services.AddSingleton<IProcessRunner>(processRunner ?? new MockProcessRunner());
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(containerRuntime ?? new FakeContainerRuntime());
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        builder.Services.AddSingleton<IAcrLoginService>(sp => new FakeAcrLoginService(sp.GetRequiredService<IContainerRuntimeResolver>()));
    }

    private sealed class NoOpDeploymentStateManager : IDeploymentStateManager
    {
        public string? StateFilePath => null;

        public Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeploymentStateSection(sectionName, [], 0));

        public Task<DeploymentStateSection> AcquireCurrentSectionAsync(string sectionName, CancellationToken cancellationToken = default)
            => AcquireSectionAsync(sectionName, cancellationToken);

        public Task DeleteSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearAllStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpBicepProvisioner : IBicepProvisioner
    {
        public Func<AzureBicepResource, bool> CanReuse { get; init; } = _ => true;
        public ConcurrentQueue<string> ProvisionedResources { get; } = new();

        public Task<bool> ConfigureResourceAsync(AzureBicepResource resource, ProvisioningContext? deploymentContext, CancellationToken cancellationToken)
        {
            return Task.FromResult(CanReuse(resource));
        }

        public Task GetOrCreateResourceAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken)
        {
            ProvisionedResources.Enqueue(resource.Name);
            return Task.CompletedTask;
        }

        public Task<bool> ReconcileDeploymentStateAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }
    }

    private static InMemoryDeploymentStateManager CreateSavedAzureDeployment()
    {
        var state = new InMemoryDeploymentStateManager();
        state.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = TestResourceGroupName,
            ["SubscriptionId"] = TestSubscriptionId,
            ["Location"] = "westus2"
        });
        return state;
    }

    private sealed class FailingBicepProvisioner : IBicepProvisioner
    {
        public Task<bool> ConfigureResourceAsync(AzureBicepResource resource, ProvisioningContext? deploymentContext, CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }

        public Task GetOrCreateResourceAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken)
        {
            // Build a mock Azure Response with JSON error body, simulating what the ARM
            // deployment API returns when a deployment fails. This ensures the
            // ExtractDetailedErrorMessage method can parse the JSON and produce a clean
            // error message rather than falling back to the verbose Message property.
            var jsonContent = """{"error":{"code":"LocationNotAvailableForResourceType","message":"The provided location 'asia' is not available for resource type 'Microsoft.ManagedIdentity/userAssignedIdentities'."}}""";
            var response = new TestAzureResponse(400, "Bad Request", jsonContent);

            throw new global::Azure.RequestFailedException(response);
        }

        public Task<bool> ReconcileDeploymentStateAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Minimal Azure Response subclass for testing. Provides JSON content that
    /// ExtractDetailedErrorMessage can parse, simulating a real Azure SDK error.
    /// </summary>
    private sealed class TestAzureResponse : global::Azure.Response
    {
        private readonly int _status;
        private readonly string _reasonPhrase;

        public TestAzureResponse(int status, string reasonPhrase, string content)
        {
            _status = status;
            _reasonPhrase = reasonPhrase;
            ContentStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        }

        public override int Status => _status;
        public override string ReasonPhrase => _reasonPhrase;
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose() { }
        protected override bool TryGetHeader(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) { value = null; return false; }
        protected override bool TryGetHeaderValues(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IEnumerable<string>? values) { values = null; return false; }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<global::Azure.Core.HttpHeader> EnumerateHeaders() => [];
    }

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }

    private sealed class TestFunctionsProject : IProjectMetadata
    {
        public string ProjectPath => "functions-project";

        public LaunchSettings LaunchSettings => new()
        {
            Profiles = new Dictionary<string, LaunchProfile>
            {
                ["funcapp"] = new()
                {
                    CommandLineArgs = "--port 7071",
                    LaunchBrowser = false,
                }
            }
        };
    }

    [Fact]
    public async Task DeployAsync_FirstDeployment_SavesStateToFile()
    {
        var appHostSha = "testsha1first";

        using var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            $"AppHost:Operation=publish",
            $"Pipeline:OutputPath=./",
            $"Pipeline:Step=deploy",
            $"AppHostSha={appHostSha}");

        ConfigureTestServicesWithFileDeploymentStateManager(builder, bicepProvisioner: new NoOpBicepProvisioner());

        builder.AddAzureProvisioning();

        using var app = builder.Build();

        var deploymentStateManager = app.Services.GetRequiredService<IDeploymentStateManager>();
        var deploymentStatePath = deploymentStateManager.StateFilePath;
        Assert.NotNull(deploymentStatePath);

        if (File.Exists(deploymentStatePath))
        {
            File.Delete(deploymentStatePath);
        }

        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        Assert.True(File.Exists(deploymentStatePath));
        var stateContent = await File.ReadAllTextAsync(deploymentStatePath);
        var stateJson = JsonNode.Parse(stateContent);
        Assert.NotNull(stateJson);
        Assert.True(stateJson.AsObject().ContainsKey("Azure:SubscriptionId"));

        if (File.Exists(deploymentStatePath))
        {
            File.Delete(deploymentStatePath);
        }
    }

    [Fact]
    public async Task DeployAsync_WithCachedDeploymentState_LoadsFromCache()
    {
        var appHostSha = "testsha2cache";
        var deploymentStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".aspire",
            "deployments",
            appHostSha,
            $"production.json"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(deploymentStatePath)!);
        var cachedState = new JsonObject
        {
            ["Azure:SubscriptionId"] = "cached-sub-12345678-1234-1234-1234-123456789012",
            ["Azure:Location"] = "westus2",
            ["Azure:ResourceGroup"] = "cached-rg-test"
        };
        await File.WriteAllTextAsync(deploymentStatePath, cachedState.ToJsonString());

        using var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            $"AppHost:Operation=publish",
            $"Pipeline:OutputPath=./",
            $"Pipeline:Step=deploy",
            $"AppHostSha={appHostSha}");

        ConfigureTestServicesWithFileDeploymentStateManager(builder, bicepProvisioner: new NoOpBicepProvisioner());
        builder.AddAzureProvisioning();

        using var app = builder.Build();

        // Verify that the cached state was loaded into configuration
        Assert.Equal("cached-sub-12345678-1234-1234-1234-123456789012", builder.Configuration["Azure:SubscriptionId"]);
        Assert.Equal("westus2", builder.Configuration["Azure:Location"]);
        Assert.Equal("cached-rg-test", builder.Configuration["Azure:ResourceGroup"]);

        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        // Verify that the state file still exists after deployment
        Assert.True(File.Exists(deploymentStatePath));

        if (File.Exists(deploymentStatePath))
        {
            File.Delete(deploymentStatePath);
        }
    }

    [Fact]
    public async Task DeployAsync_WithClearCacheFlag_DoesNotSaveState()
    {
        var appHostSha = "testsha3clear";

        using var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            $"AppHost:Operation=publish",
            $"Pipeline:OutputPath=./",
            $"Pipeline:ClearCache=true",
            $"AppHostSha={appHostSha}");

        ConfigureTestServicesWithFileDeploymentStateManager(builder, bicepProvisioner: new NoOpBicepProvisioner());

        builder.AddAzureProvisioning();

        using var app = builder.Build();

        var deploymentStateManager = app.Services.GetRequiredService<IDeploymentStateManager>();
        var deploymentStatePath = deploymentStateManager.StateFilePath;
        Assert.NotNull(deploymentStatePath);

        if (File.Exists(deploymentStatePath))
        {
            File.Delete(deploymentStatePath);
        }

        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        Assert.False(File.Exists(deploymentStatePath));
    }

    [Fact]
    public async Task DeployAsync_WithStagingEnvironment_UsesStagingStateFile()
    {
        var appHostSha = "testsha4stage";

        using var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            "AppHost:Operation=publish",
            $"Pipeline:OutputPath=./",
            $"Pipeline:Step=deploy",
            $"AppHostSha={appHostSha}");

        ConfigureTestServicesWithFileDeploymentStateManager(builder, bicepProvisioner: new NoOpBicepProvisioner(), environmentName: "Staging");

        builder.AddAzureProvisioning();

        using var app = builder.Build();

        var deploymentStateManager = app.Services.GetRequiredService<IDeploymentStateManager>();
        var stagingStatePath = deploymentStateManager.StateFilePath;
        Assert.NotNull(stagingStatePath);
        Assert.EndsWith("staging.json", stagingStatePath);

        if (File.Exists(stagingStatePath))
        {
            File.Delete(stagingStatePath);
        }

        await app.StartAsync().DefaultTimeout();
        await app.WaitForShutdownAsync().DefaultTimeout();

        Assert.True(File.Exists(stagingStatePath));
        var stateContent = await File.ReadAllTextAsync(stagingStatePath);
        var stateJson = JsonNode.Parse(stateContent);
        Assert.NotNull(stateJson);

        if (File.Exists(stagingStatePath))
        {
            File.Delete(stagingStatePath);
        }
    }

    [Fact]
    public async Task DeployAsync_WithSavedParameters_ReloadsAllParameterTypesFromDeploymentState()
    {
        // This test verifies the end-to-end flow for all parameter types:
        // 1. Regular parameters (Parameters:name)
        // 2. Connection strings (ConnectionStrings:name)
        // 3. Custom configuration key parameters (CustomSection:Key)
        // All should be saved to deployment state and reloaded on next deployment

        var appHostSha = Guid.NewGuid().ToString();

        string? firstDeploymentState = null;
        string? secondDeploymentState = null;
        string? deploymentStatePath = null;

        // ===== First deployment - prompt and save =====
        using (var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            "AppHost:Operation=publish",
            "Pipeline:OutputPath=./",
            "Pipeline:Step=deploy",
            $"AppHostSha={appHostSha}"))
        {
            var testInteractionService = new TestInteractionService();
            ConfigureTestServicesWithFileDeploymentStateManager(
                builder,
                bicepProvisioner: new NoOpBicepProvisioner(),
                environmentName: "Production");
            builder.Services.AddSingleton<IInteractionService>(testInteractionService);

            // Add all three types of parameters
            var regularParam = builder.AddParameter("api-key");
            var connectionStringParam = builder.AddConnectionString("mydb");
            var customKeyParam = builder.AddParameterFromConfiguration("custom-setting", "MyApp:Setting");

            builder.AddAzureProvisioning();

            using var app = builder.Build();

            // Get the actual deployment state file path
            var deploymentStateManager = app.Services.GetRequiredService<IDeploymentStateManager>();
            deploymentStatePath = deploymentStateManager.StateFilePath;
            Assert.NotNull(deploymentStatePath);
            Assert.False(File.Exists(deploymentStatePath));

            var runTask = Task.Run(app.Run);

            // Wait for parameter prompting
            var parameterInputs = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
            Assert.Equal("Set unresolved parameters", parameterInputs.Title);

            // Verify all three parameters are prompted
            Assert.Equal(3, parameterInputs.Inputs.Count);

            // Provide values for all parameters
            var apiKeyInput = parameterInputs.Inputs["api-key"];
            var dbInput = parameterInputs.Inputs["mydb"];
            var customInput = parameterInputs.Inputs["custom-setting"];

            apiKeyInput.Value = "secret-key-12345";
            dbInput.Value = "Server=localhost;Database=mydb";
            customInput.Value = "custom-value-xyz";

            parameterInputs.CompletionTcs.SetResult(InteractionResult.Ok(parameterInputs.Inputs));

            await runTask.DefaultTimeout();

            // Verify parameter values were set correctly
            Assert.Equal("secret-key-12345", await regularParam.Resource.GetValueAsync(default));
            Assert.Equal("Server=localhost;Database=mydb", await connectionStringParam.Resource.GetValueAsync(default));
            Assert.Equal("custom-value-xyz", await customKeyParam.Resource.GetValueAsync(default));

            // Capture the state file contents after first deployment
            Assert.True(File.Exists(deploymentStatePath));
            firstDeploymentState = await File.ReadAllTextAsync(deploymentStatePath);

            // Verify the state after first deployment to ensure parameters are saved with correct keys
            await Verify(firstDeploymentState)
                .UseMethodName($"{nameof(DeployAsync_WithSavedParameters_ReloadsAllParameterTypesFromDeploymentState)}_FirstDeployment");
        }

        // ===== Second deployment - should load from state without prompting =====
        using (var builder = TestDistributedApplicationBuilder.Create(
            testOutputHelper,
            "AppHost:Operation=publish",
            "Pipeline:OutputPath=./",
            "Pipeline:Step=deploy",
            $"AppHostSha={appHostSha}"))
        {
            var testInteractionService = new TestInteractionService();
            ConfigureTestServicesWithFileDeploymentStateManager(
                builder,
                bicepProvisioner: new NoOpBicepProvisioner(),
                environmentName: "Production");
            builder.Services.AddSingleton<IInteractionService>(testInteractionService);

            // Add the same parameters
            var regularParam = builder.AddParameter("api-key");
            var connectionStringParam = builder.AddConnectionString("mydb");
            var customKeyParam = builder.AddParameterFromConfiguration("custom-setting", "MyApp:Setting");

            builder.AddAzureEnvironment();

            using var app = builder.Build();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var runTask = Task.Run(() => app.RunAsync(cts.Token));

            // Give the deployment time to complete
            await Task.Delay(TimeSpan.FromSeconds(1));

            // CRITICAL: Verify NO prompting occurred because all values were loaded from state
            // This is the key assertion - if the JsonFlattener was broken, keys would be saved as "Parameters:api-key:"
            // and the configuration system wouldn't find them, causing prompts on the second deployment
            if (testInteractionService.Interactions.Reader.Count > 0)
            {
                // Debug: See what's being prompted
                var interaction = await testInteractionService.Interactions.Reader.ReadAsync().DefaultTimeout();
                var parameterNames = string.Join(", ", interaction.Inputs.Select(i => i.Label));
                Assert.Fail($"Expected no prompting but got {interaction.Inputs.Count} parameter(s): {parameterNames}");
            }
            Assert.Equal(0, testInteractionService.Interactions.Reader.Count);

            // Verify all parameter values are accessible at runtime (loaded from state)
            Assert.Equal("secret-key-12345", await regularParam.Resource.GetValueAsync(default));
            Assert.Equal("Server=localhost;Database=mydb", await connectionStringParam.Resource.GetValueAsync(default));
            Assert.Equal("custom-value-xyz", await customKeyParam.Resource.GetValueAsync(default));

            // Capture the state file contents after second deployment
            Assert.True(File.Exists(deploymentStatePath));
            secondDeploymentState = await File.ReadAllTextAsync(deploymentStatePath);
        }

        // Verify both deployment states using snapshots
        await Verify(new
        {
            FirstDeploymentState = firstDeploymentState,
            SecondDeploymentState = secondDeploymentState
        });

        // Clean up
        if (deploymentStatePath is not null && File.Exists(deploymentStatePath))
        {
            File.Delete(deploymentStatePath);
        }
    }

    private static void ConfigureTestServicesWithFileDeploymentStateManager(
        IDistributedApplicationTestingBuilder builder,
        IBicepProvisioner? bicepProvisioner = null,
        string? environmentName = null)
    {
        var options = ProvisioningTestHelpers.CreateOptions();
        var environment = new TestHostEnvironment
        {
            ApplicationName = "TestApp",
            EnvironmentName = environmentName ?? "Test"
        };
        var logger = ProvisioningTestHelpers.CreateLogger();
        var armClientProvider = ProvisioningTestHelpers.CreateArmClientProvider();
        var azurePrincipalProvider = ProvisioningTestHelpers.CreateAzurePrincipalProvider();
        var tokenCredentialProvider = ProvisioningTestHelpers.CreateTokenCredentialProvider();

        builder.Services.AddSingleton<IHostEnvironment>(environment);
        builder.Services.AddSingleton(armClientProvider);
        builder.Services.AddSingleton(azurePrincipalProvider);
        builder.Services.AddSingleton(tokenCredentialProvider);
        builder.Services.AddSingleton(logger);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IProvisioningContextProvider, PublishModeProvisioningContextProvider>();

        if (bicepProvisioner is not null)
        {
            builder.Services.AddSingleton(bicepProvisioner);
        }

        builder.Services.AddSingleton<IProcessRunner>(new MockProcessRunner());
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(new FakeContainerRuntime());
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        builder.Services.AddSingleton<IAcrLoginService>(sp => new FakeAcrLoginService(sp.GetRequiredService<IContainerRuntimeResolver>()));
    }

    [Fact]
    public async Task DestroyAsync_WithAzureState_DeletesResourceGroup()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Destroy);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "rg-test-destroy",
            ["SubscriptionId"] = "12345678-1234-1234-1234-123456789012",
            ["Location"] = "westus2"
        });

        var testResourceGroup = new TestResourceGroupResource("rg-test-destroy");
        var armClientProvider = new TestArmClientProvider(testResourceGroup);

        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        var testInteractionService = new TestInteractionService();
        ConfigureTestServices(builder, interactionService: testInteractionService, bicepProvisioner: new NoOpBicepProvisioner(), armClientProvider: armClientProvider, activityReporter: mockActivityReporter, deploymentStateManager: stateManager, setDefaultProvisioningOptions: false);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        builder.AddAzureContainerAppEnvironment("aca");
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        // Verify the resource group was actually deleted via ARM
        Assert.True(testResourceGroup.WasDeleteCalled, "DeleteAsync should have been called on the resource group");
        Assert.True(testResourceGroup.WasGetResourcesCalled, "GetResourcesAsync should have been called to enumerate resources before deletion");
    }

    [Fact]
    public async Task DestroyAsync_WithNoAzureState_ReportsNothingToDestroy()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Destroy);
        var stateManager = new InMemoryDeploymentStateManager();
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);

        ConfigureTestServices(builder, bicepProvisioner: new NoOpBicepProvisioner(), activityReporter: mockActivityReporter, deploymentStateManager: stateManager, setDefaultProvisioningOptions: false);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        builder.AddAzureContainerAppEnvironment("aca");
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        // Verify it reported nothing to destroy
        var completedSteps = mockActivityReporter.CompletedSteps;
        Assert.Contains(completedSteps, s => s.CompletionText.Contains("Nothing to destroy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DestroyAsync_NonInteractiveWithoutYes_FailsFast()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Destroy);
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("Azure", new JsonObject
        {
            ["ResourceGroup"] = "rg-test-destroy",
            ["SubscriptionId"] = "12345678-1234-1234-1234-123456789012"
        });

        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);
        // Non-interactive: interaction service with IsAvailable = false
        var nonInteractiveService = new TestInteractionService { IsAvailable = false };
        ConfigureTestServices(builder, interactionService: nonInteractiveService, bicepProvisioner: new NoOpBicepProvisioner(), activityReporter: mockActivityReporter, deploymentStateManager: stateManager, setDefaultProvisioningOptions: false);
        // Yes is NOT set — should fail fast

        builder.AddAzureContainerAppEnvironment("aca");
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        // The pipeline should have failed with a message about --yes
        var completedSteps = mockActivityReporter.CompletedSteps;
        Assert.Contains(completedSteps, s => s.CompletionText.Contains("--yes", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeployAsync_FailingTokenCredential_ShowsLoginMessage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);

        ConfigureTestServices(builder, activityReporter: mockActivityReporter);

        // Override AFTER ConfigureTestServices so our failing provider wins
        builder.Services.AddSingleton<ITokenCredentialProvider>(new FailingTokenCredentialProvider());

        builder.AddAzureEnvironment();
        builder.AddAzureContainerAppEnvironment("aca");
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        var completedSteps = mockActivityReporter.CompletedSteps;
        var loginStep = completedSteps.FirstOrDefault(s => s.StepTitle == "validate-azure-login");

        Assert.Equal(CompletionState.CompletedWithError, loginStep.CompletionState);
        Assert.Contains("az login", loginStep.CompletionText);
    }

    [Fact]
    public async Task DeployAsync_ValidTokenCredential_ShowsSuccessMessage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper, step: WellKnownPipelineSteps.Deploy);
        var mockActivityReporter = new TestPipelineActivityReporter(testOutputHelper);

        ConfigureTestServices(builder, activityReporter: mockActivityReporter, bicepProvisioner: new NoOpBicepProvisioner());

        builder.AddAzureEnvironment();
        builder.AddAzureContainerAppEnvironment("aca");
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync().DefaultTimeout();

        var completedSteps = mockActivityReporter.CompletedSteps;
        var loginStep = completedSteps.FirstOrDefault(s => s.StepTitle == "validate-azure-login");

        Assert.Equal(CompletionState.Completed, loginStep.CompletionState);
        Assert.Contains("validated successfully", loginStep.CompletionText);
    }

    private sealed class FailingTokenCredentialProvider : ITokenCredentialProvider
    {
        public global::Azure.Core.TokenCredential TokenCredential => new FailingTokenCredential();
    }

    private sealed class FailingTokenCredential : global::Azure.Core.TokenCredential
    {
        public override global::Azure.Core.AccessToken GetToken(global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken = default)
        {
            throw new global::Azure.Identity.CredentialUnavailableException("No credential available. Run 'az login' to authenticate.");
        }

        public override ValueTask<global::Azure.Core.AccessToken> GetTokenAsync(global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken = default)
        {
            throw new global::Azure.Identity.CredentialUnavailableException("No credential available. Run 'az login' to authenticate.");
        }
    }
}
#pragma warning restore CS0618
