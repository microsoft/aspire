// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.AppContainers;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Azure.Provisioning.ContainerRegistry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Aspire.Hosting.Utils.AzureManifestUtils;

namespace Aspire.Hosting.Azure.Tests;

public class AzureContainerRegistryTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task AddAzureContainerRegistry_AddsResourceAndImplementsIContainerRegistry()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        _ = builder.AddAzureContainerRegistry("acr");

        // Build & execute hooks
        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var registryResource = Assert.Single(model.Resources.OfType<AzureContainerRegistryResource>());
        var registryInterface = Assert.IsType<IContainerRegistry>(registryResource, exactMatch: false);

        Assert.NotNull(registryInterface);
        Assert.NotNull(registryInterface.Name);
        Assert.NotNull(registryInterface.Endpoint);
    }

    [Fact]
    public async Task UnreferencedRegistry_DoesNotGetDefaultRoleAssignmentsInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        Assert.Empty(registry.Resource.Annotations.OfType<DefaultRoleAssignmentsAnnotation>());
        Assert.DoesNotContain(model.Resources, resource => resource.Name == "registry-roles");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddAzureContainerRegistry_DeploymentOnlyInRunMode(bool existing)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        if (existing)
        {
            var registryName = builder.AddParameter("registryName", "existingRegistry");
            var registryResourceGroup = builder.AddParameter("registryResourceGroup", "existingResourceGroup");
            registry.AsExisting(registryName, registryResourceGroup);
        }

        builder.AddAzureContainerAppEnvironment("env").WithAzureContainerRegistry(registry);
        var workload = builder.AddContainer("workload", "unused");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Empty(model.Resources.OfType<AzureContainerRegistryResource>());
#pragma warning disable ASPIRECOMPUTE003 // Registry targeting is an experimental API.
        var target = Assert.Single(workload.Resource.Annotations.OfType<RegistryTargetAnnotation>());
        Assert.Same(registry.Resource, target.Registry);
#pragma warning restore ASPIRECOMPUTE003
    }

    public enum ReferenceStyle
    {
        Direct,
        Required,
        InterfaceTyped,
        Polyglot
    }

    [Theory]
    [InlineData(ReferenceStyle.Direct)]
    [InlineData(ReferenceStyle.Required)]
    [InlineData(ReferenceStyle.InterfaceTyped)]
    [InlineData(ReferenceStyle.Polyglot)]
    public async Task WithReference_ProvisionsRegistryInRunMode(ReferenceStyle style)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        var consumer = builder.AddContainer("consumer", "unused");

        switch (style)
        {
            case ReferenceStyle.Direct:
                consumer.WithReference(registry);
                break;
            case ReferenceStyle.Required:
                consumer.WithReference(registry, optional: false);
                break;
            case ReferenceStyle.InterfaceTyped:
                consumer.WithReference((IResourceBuilder<IResourceWithConnectionString>)registry);
                break;
            case ReferenceStyle.Polyglot:
                var dispatcher = typeof(ResourceBuilderExtensions)
                    .GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    .Single(method => method.Name == nameof(ResourceBuilderExtensions.WithReference)
                        && method.GetParameters() is { Length: 5 } parameters
                        && parameters[1].ParameterType == typeof(IResourceBuilder<IResource>));
                dispatcher.MakeGenericMethod(typeof(ContainerResource))
                    .Invoke(null, [consumer, registry, null, false, null]);
                break;
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Collection(
            AzureResourcePreparer.GetAzureResourcesFromAppModel(model).Select(r => r.AzureResource.Name),
            name => Assert.Equal("registry", name),
            name => Assert.Equal("registry-roles", name));
#pragma warning disable ASPIRECOMPUTE003 // Registry targeting is an experimental API.
        Assert.Same(registry.Resource, Assert.Single(consumer.Resource.Annotations.OfType<RegistryTargetAnnotation>()).Registry);
#pragma warning restore ASPIRECOMPUTE003
        Assert.NotEmpty(registry.Resource.Annotations.OfType<ResourceCommandAnnotation>());
    }

    [Fact]
    public async Task WithReference_OnlyProvisionsReferencedRegistryInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        _ = builder.AddAzureContainerRegistry("unused");
        var consumer = builder.AddContainer("consumer", "unused").WithReference(registry);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Collection(
            AzureResourcePreparer.GetAzureResourcesFromAppModel(model).Select(r => r.AzureResource.Name),
            name => Assert.Equal("registry", name),
            name => Assert.Equal("registry-roles", name));
#pragma warning disable ASPIRECOMPUTE003 // Registry targeting is an experimental API.
        Assert.Contains(
            consumer.Resource.Annotations.OfType<RegistryTargetAnnotation>(),
            annotation => ReferenceEquals(annotation.Registry, registry.Resource));
#pragma warning restore ASPIRECOMPUTE003
    }

    [Fact]
    public async Task RunModeReferenceSteps_AreSerialized()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var firstRegistry = builder.AddAzureContainerRegistry("a-registry");
        var secondRegistry = builder.AddAzureContainerRegistry("b-registry");

        using var app = builder.Build();

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var pipelineContext = new PipelineContext(
            model,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            CancellationToken.None);

        async Task<PipelineStep> GetRetentionStepAsync(AzureContainerRegistryResource registry)
        {
            var factoryContext = new PipelineStepFactoryContext
            {
                PipelineContext = pipelineContext,
                Resource = registry
            };

            var steps = new List<PipelineStep>();
            foreach (var annotation in registry.Annotations.OfType<PipelineStepAnnotation>())
            {
                steps.AddRange(await annotation.CreateStepsAsync(factoryContext));
            }

            return Assert.Single(steps, step => step.Name == $"resolve-azure-container-registry-run-mode-{registry.Name}");
        }

        var firstStep = await GetRetentionStepAsync(firstRegistry.Resource);
        var secondStep = await GetRetentionStepAsync(secondRegistry.Resource);

        Assert.Contains(WellKnownPipelineSteps.ValidateComputeEnvironments, firstStep.DependsOnSteps);
        Assert.Contains(firstStep.Name, secondStep.DependsOnSteps);
    }

    [Fact]
    public async Task RunModeReferenceSteps_IgnoreRegistriesAddedWithoutStep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        builder.AddResource(new AzureContainerRegistryResource("a-registry", _ => { }));
        var registry = builder.AddAzureContainerRegistry("b-registry");
        builder.AddContainer("consumer", "unused").WithReference(registry);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Contains(app.Services.GetRequiredService<DistributedApplicationModel>().Resources, r => ReferenceEquals(r, registry.Resource));
    }

    [Fact]
    public async Task WithEnvironmentCallback_ProvisionsRegistryInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        builder.AddContainer("consumer", "unused")
            .WithReference(registry)
            .WithEnvironment(context => context.EnvironmentVariables["REGISTRY_ENDPOINT"] = registry.Resource.RegistryEndpoint);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Contains(registry.Resource, model.Resources);
    }

    [Fact]
    public async Task WithEnvironmentCallbackOnly_CurrentlyDoesNotProvisionRegistryInRunMode()
    {
        // This records a current limitation, not a requirement to exclude callback-only references.
        // Update or remove this test if run-mode dependency discovery learns to retain registries from callbacks.
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        builder.AddContainer("consumer", "unused")
            .WithEnvironment(context => context.EnvironmentVariables["REGISTRY_ENDPOINT"] = registry.Resource.RegistryEndpoint);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Empty(AzureResourcePreparer.GetAzureResourcesFromAppModel(model));
    }

    [Fact]
    public async Task WithEnvironmentReferenceExpression_ProvisionsRegistryInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        builder.AddContainer("consumer", "unused")
            .WithEnvironment("REGISTRY_ENDPOINT", $"{registry.Resource.RegistryEndpoint}");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Contains(registry.Resource, model.Resources);
    }

    [Fact]
    public async Task UnreferencedRegistry_DoesNotEvaluateDeferredEnvironmentCallbacksInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        var api = builder.AddContainer("api", "unused").WithHttpEndpoint();
        builder.AddContainer("consumer", "unused")
            .WithEnvironment("API_URL", () => api.GetEndpoint("http").Url);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.DoesNotContain(registry.Resource, model.Resources);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DefaultRegistry_IsProvisionedInRunModeOnlyWhenReferenced(bool useContainerApps, bool referenceRegistry)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = useContainerApps
            ? builder.AddAzureContainerAppEnvironment("env").GetAzureContainerRegistry()
            : builder.AddAzureAppServiceEnvironment("env").GetAzureContainerRegistry();

        if (referenceRegistry)
        {
            builder.AddContainer("consumer", "unused").WithReference(registry);
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Equal(referenceRegistry, model.Resources.Contains(registry.Resource));
        Assert.Equal(referenceRegistry, model.Resources.Any(r => r.Name == "env-acr-roles"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultRegistry_GrantsAcrPullToReferencingWorkloadInPublishMode(bool useContainerApps)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        var registry = useContainerApps
            ? builder.AddAzureContainerAppEnvironment("env").GetAzureContainerRegistry()
            : builder.AddAzureAppServiceEnvironment("env").GetAzureContainerRegistry();
        var consumer = builder.AddContainer("consumer", "unused").WithReference(registry);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var roleAssignment = Assert.Single(
            consumer.Resource.Annotations.OfType<RoleAssignmentAnnotation>(),
            annotation => ReferenceEquals(annotation.Target, registry.Resource));
        Assert.Contains(roleAssignment.Roles, role => role.Id == ContainerRegistryBuiltInRole.AcrPull.ToString());
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run, false)]
    [InlineData(DistributedApplicationOperation.Run, true)]
    [InlineData(DistributedApplicationOperation.Publish, false)]
    [InlineData(DistributedApplicationOperation.Publish, true)]
    public async Task WithReference_GeneratesRoleAssignments(DistributedApplicationOperation operation, bool existing)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation, testOutputHelper);
        if (operation == DistributedApplicationOperation.Publish)
        {
            builder.Services.Configure<AzureProvisioningOptions>(options => options.SupportsTargetedRoleAssignments = true);
        }

        var registry = builder.AddAzureContainerRegistry("registry");
        if (existing)
        {
            registry.AsExisting(
                builder.AddParameter("registryName", "existingRegistry"),
                builder.AddParameter("registryResourceGroup", "existingResourceGroup"));
        }

        builder.AddContainer("consumer", "unused").WithReference(registry);

        await VerifyAllAzureBicep(builder);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run)]
    [InlineData(DistributedApplicationOperation.Publish)]
    public async Task WithReference_RespectsExplicitRoleAssignments(DistributedApplicationOperation operation)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation, testOutputHelper);
        if (operation == DistributedApplicationOperation.Publish)
        {
            builder.Services.Configure<AzureProvisioningOptions>(options => options.SupportsTargetedRoleAssignments = true);
        }

        var registry = builder.AddAzureContainerRegistry("registry");
        builder.AddContainer("consumer", "unused")
            .WithReference(registry)
            .WithRoleAssignments(registry, ContainerRegistryBuiltInRole.AcrPush);

        await VerifyAllAzureBicep(builder);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run, true)]
    [InlineData(DistributedApplicationOperation.Run, false)]
    [InlineData(DistributedApplicationOperation.Publish, true)]
    [InlineData(DistributedApplicationOperation.Publish, false)]
    public async Task WithReference_RespectsClearedDefaultRoleAssignments(DistributedApplicationOperation operation, bool clearBeforeReference)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation, testOutputHelper);
        if (operation == DistributedApplicationOperation.Publish)
        {
            builder.AddAzureContainerAppEnvironment("env");
        }

        var registry = builder.AddAzureContainerRegistry("registry");
        if (clearBeforeReference)
        {
            registry.ClearDefaultRoleAssignments();
        }

        builder.AddContainer("consumer", "unused").WithReference(registry);

        if (!clearBeforeReference)
        {
            registry.ClearDefaultRoleAssignments();
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        Assert.Contains(registry.Resource, model.Resources);
        Assert.DoesNotContain(model.Resources, r => r.Name is "registry-roles" or "consumer-roles-registry");
    }

    [Fact]
    public async Task WithReference_GrantsAcrPullToWorkloadIdentityInContainerApps()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        builder.AddAzureContainerAppEnvironment("env");
        var registry = builder.AddAzureContainerRegistry("registry");
        builder.AddContainer("consumer", "unused").WithReference(registry);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var consumer = Assert.Single(model.Resources.OfType<ContainerResource>(), r => r.Name == "consumer");
        var identity = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "consumer-identity");
        var roles = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "consumer-roles-registry");

        Assert.True(consumer.TryGetLastAnnotation<DeploymentTargetAnnotation>(out var target));
        var containerApp = Assert.IsAssignableFrom<AzureProvisioningResource>(target.DeploymentTarget);

        var (containerAppManifest, containerAppBicep) = await GetManifestWithBicep(containerApp);
        var (rolesManifest, rolesBicep) = await GetManifestWithBicep(roles);
        var (identityManifest, identityBicep) = await GetManifestWithBicep(identity);

        await Verify(containerAppManifest.ToString(), "json")
            .AppendContentAsFile(containerAppBicep, "bicep")
            .AppendContentAsFile(rolesManifest.ToString(), "json")
            .AppendContentAsFile(rolesBicep, "bicep")
            .AppendContentAsFile(identityManifest.ToString(), "json")
            .AppendContentAsFile(identityBicep, "bicep");
    }

    [Fact]
    public async Task WithReference_InjectsConnectionInformation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        var consumer = builder.AddContainer("consumer", "unused").WithReference(registry, connectionName: "images");
        registry.Resource.Outputs["loginServer"] = "myregistry.azurecr.io";

        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            consumer.Resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance);

        await Verify(environment);
    }

    [Fact]
    public async Task WithReference_WritesConnectionStringManifest()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("my-registry");
        var consumer = builder.AddContainer("consumer", "unused").WithReference(registry);

        var consumerManifest = await ManifestUtils.GetManifest(consumer.Resource);
        var (registryManifest, _) = await AzureManifestUtils.GetManifestWithBicep(registry.Resource);

        await Verify(new JsonObject
        {
            ["consumer"] = consumerManifest.DeepClone(),
            ["registry"] = registryManifest.DeepClone()
        }.ToString(), "json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithReference_RejectsWithRunMode(bool referenceFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry").RunAsExisting("registry", "group");
        var consumer = builder.AddContainer("consumer", "unused");

        if (referenceFirst)
        {
            consumer.WithReference(registry);
            registry.WithRunMode("registry.azurecr.io");
        }
        else
        {
            registry.WithRunMode("registry.azurecr.io");
            consumer.WithReference(registry);
        }

        using var app = builder.Build();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteBeforeStartHooksAsync(app, default));
        Assert.Contains("uses WithRunMode", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task GetAzureContainerRegistry_AfterWithRunMode_PreservesFacade(bool useContainerApps, bool useExplicitRegistry)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var explicitRegistry = useExplicitRegistry ? builder.AddAzureContainerRegistry("registry") : null;
        Func<IResourceBuilder<AzureContainerRegistryResource>> getRegistry;

        if (useContainerApps)
        {
            var environment = builder.AddAzureContainerAppEnvironment("env");
            if (explicitRegistry is not null)
            {
                environment.WithAzureContainerRegistry(explicitRegistry);
            }

            getRegistry = () => environment.GetAzureContainerRegistry();
        }
        else
        {
            var environment = builder.AddAzureAppServiceEnvironment("env");
            if (explicitRegistry is not null)
            {
                environment.WithAzureContainerRegistry(explicitRegistry);
            }

            getRegistry = () => environment.GetAzureContainerRegistry();
        }

        var registry = getRegistry().RunAsExisting("existingRegistry", "existingResourceGroup")
            .WithRunMode("myregistry.azurecr.io");
#pragma warning disable ASPIRECOMPUTE003 // Container registry facades are experimental.
        var facade = Assert.Single(builder.Resources.OfType<ContainerRegistryResource>());

        Assert.Same(registry.Resource, getRegistry().Resource);
        Assert.Same(registry.Resource, getRegistry().Resource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Same(facade, Assert.Single(model.Resources.OfType<ContainerRegistryResource>()));
        Assert.Empty(model.Resources.OfType<AzureContainerRegistryResource>());
        Assert.Equal("myregistry.azurecr.io", await ((IContainerRegistry)facade).Endpoint.GetValueAsync(default));
#pragma warning restore ASPIRECOMPUTE003
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithRunMode_AddsNonProvisionableRegistryReference(bool useAsExisting)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registryName = builder.AddParameter("registryName", "existingRegistry");
        var registryResourceGroup = builder.AddParameter("registryResourceGroup", "existingResourceGroup");

        var registry = builder.AddAzureContainerRegistry("registry");
        if (useAsExisting)
        {
            registry.AsExisting(registryName, registryResourceGroup);
        }
        else
        {
            registry.RunAsExisting(registryName, registryResourceGroup);
        }

        Assert.Same(registry, registry.WithRunMode("myregistry.azurecr.io").WithRunMode("myregistry.azurecr.io"));
        var workload = builder.AddContainer("workload", "unused");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Empty(model.Resources.OfType<AzureContainerRegistryResource>());
        Assert.Empty(model.Resources.OfType<AzureProvisioningResource>());
#pragma warning disable ASPIRECOMPUTE003 // Container registry facades and target metadata are experimental.
        var runModeResource = Assert.Single(model.Resources.OfType<ContainerRegistryResource>());
        Assert.Equal("Azure Container Registry", runModeResource.ResourceTypeDisplayName);
        var icon = Assert.Single(runModeResource.Annotations.OfType<ResourceIconAnnotation>());
        Assert.Equal("Archive", icon.IconName);
        var target = Assert.Single(workload.Resource.Annotations.OfType<RegistryTargetAnnotation>());
        Assert.Same(runModeResource, target.Registry);
        Assert.Equal("myregistry.azurecr.io", await target.Registry.Endpoint.GetValueAsync(default));
        Assert.Equal("registry", await target.Registry.Name.GetValueAsync(default));
#pragma warning restore ASPIRECOMPUTE003
    }

    [Fact]
    public void WithRunMode_RequiresExistingResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");

        var exception = Assert.Throws<InvalidOperationException>(() => registry.WithRunMode("myregistry.azurecr.io"));

        Assert.Contains("must be marked as existing", exception.Message, StringComparison.Ordinal);
#pragma warning disable ASPIRECOMPUTE003 // ContainerRegistryResource is experimental.
        Assert.Empty(builder.Resources.OfType<ContainerRegistryResource>());
#pragma warning restore ASPIRECOMPUTE003
    }

    [Fact]
    public void WithRunMode_RejectsDifferentEndpointOnRepeatedCalls()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry")
            .RunAsExisting("existingRegistry", "existingResourceGroup")
            .WithRunMode("myregistry.azurecr.io");

        var exception = Assert.Throws<InvalidOperationException>(() => registry.WithRunMode("another.azurecr.io"));

        Assert.Contains("already configured with a different run-mode endpoint", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithRunMode_DoesNotChangePublishOutput()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        var registry = builder.AddAzureContainerRegistry("registry");
        var (originalManifest, originalBicep) = await GetManifestWithBicep(registry.Resource);
        var originalAnnotations = registry.Resource.Annotations.ToArray();

        Assert.Same(registry, registry.WithRunMode("registry.azurecr.io").WithRunMode("registry.azurecr.io"));
        Assert.Equal(originalAnnotations, registry.Resource.Annotations.ToArray());
        Assert.Same(registry.Resource, Assert.Single(builder.Resources.OfType<AzureContainerRegistryResource>()));
        var (manifest, bicep) = await GetManifestWithBicep(registry.Resource);

        Assert.Equal(originalManifest.ToString(), manifest.ToString());
        Assert.Equal(originalBicep, bicep);
    }

    [Fact]
    public async Task WithRegistry_AttachesContainerRegistryReferenceAnnotation()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var registryBuilder = builder.AddAzureContainerRegistry("acr");
        _ = builder.AddAzureContainerAppEnvironment("env")
                   .WithAzureContainerRegistry(registryBuilder); // Extension method under test

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var environment = Assert.Single(model.Resources.OfType<AzureContainerAppEnvironmentResource>());

        Assert.True(environment.TryGetLastAnnotation<ContainerRegistryReferenceAnnotation>(out var annotation));
        Assert.Same(registryBuilder.Resource, annotation!.Registry);
    }

    [Fact]
    public async Task AddAzureContainerRegistry_GeneratesCorrectManifestAndBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        var (manifest, bicep) = await GetManifestWithBicep(acr.Resource);

        await Verify(manifest.ToString(), "json")
              .AppendContentAsFile(bicep, "bicep");
    }

    [Fact]
    public async Task WithRoleAssignments_GeneratesCorrectRoleAssignmentBicep()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        // Add container app environment since it's required for role assignments
        builder.AddAzureContainerAppEnvironment("env");

        // Create a container registry and assign roles to a project
        var acr = builder.AddAzureContainerRegistry("acr");
#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
        builder.AddProject<Project>("api", launchProfileName: null)
#pragma warning restore CS0618
            .WithRoleAssignments(acr, ContainerRegistryBuiltInRole.AcrPull, ContainerRegistryBuiltInRole.AcrPush);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var rolesResource = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "api-roles-acr");

        var (rolesManifest, rolesBicep) = await GetManifestWithBicep(rolesResource);

        await Verify(rolesManifest.ToString(), "json")
              .AppendContentAsFile(rolesBicep, "bicep");
              
    }

    [Fact]
    public void AddAsExistingResource_ShouldBeIdempotent_ForAzureContainerRegistryResource()
    {
        // Arrange
        var containerRegistryResource = new AzureContainerRegistryResource("test-acr", _ => { });
        var infrastructure = new AzureResourceInfrastructure(containerRegistryResource, "test-acr");

        // Act - Call AddAsExistingResource twice
        var firstResult = containerRegistryResource.AddAsExistingResource(infrastructure);
        var secondResult = containerRegistryResource.AddAsExistingResource(infrastructure);

        // Assert - Both calls should return the same resource instance, not duplicates
        Assert.Same(firstResult, secondResult);
    }

    [Fact]
    public async Task AddAsExistingResource_RespectsExistingAzureResourceAnnotation_ForAzureContainerRegistryResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var existingName = builder.AddParameter("existing-acr-name");
        var existingResourceGroup = builder.AddParameter("existing-acr-rg");

        var acr = builder.AddAzureContainerRegistry("test-acr")
            .AsExisting(existingName, existingResourceGroup);

        var module = builder.AddAzureInfrastructure("mymodule", infra =>
        {
            _ = acr.Resource.AddAsExistingResource(infra);
        });

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(module.Resource, skipPreparer: true);

        await Verify(manifest.ToString(), "json")
             .AppendContentAsFile(bicep, "bicep");
    }

    [Fact]
    public async Task AzureContainerRegistryHasLoginStep()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var pipelineStepAnnotations = acr.Resource.Annotations.OfType<PipelineStepAnnotation>().ToList();
        Assert.True(pipelineStepAnnotations.Count >= 2);

        var factoryContext = new PipelineStepFactoryContext
        {
            PipelineContext = null!,
            Resource = acr.Resource
        };

        var allSteps = new List<PipelineStep>();
        foreach (var annotation in pipelineStepAnnotations)
        {
            allSteps.AddRange(await annotation.CreateStepsAsync(factoryContext));
        }

        var loginStep = allSteps.FirstOrDefault(s => s.Name == "login-to-acr-acr");
        Assert.NotNull(loginStep);
        Assert.Contains("acr-login", loginStep.Tags);
    }

    [Fact]
    public async Task LoginStepRequiredByPushPrereq()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var pipelineStepAnnotations = acr.Resource.Annotations.OfType<PipelineStepAnnotation>().ToList();

        var factoryContext = new PipelineStepFactoryContext
        {
            PipelineContext = null!,
            Resource = acr.Resource
        };

        var allSteps = new List<PipelineStep>();
        foreach (var annotation in pipelineStepAnnotations)
        {
            allSteps.AddRange(await annotation.CreateStepsAsync(factoryContext));
        }

        var loginStep = allSteps.FirstOrDefault(s => s.Name == "login-to-acr-acr");
        Assert.NotNull(loginStep);
        Assert.Contains(WellKnownPipelineSteps.PushPrereq, loginStep.RequiredBySteps);
    }

    [Fact]
    public async Task AzureContainerRegistryHasProvisionStep()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var pipelineStepAnnotations = acr.Resource.Annotations.OfType<PipelineStepAnnotation>().ToList();

        var factoryContext = new PipelineStepFactoryContext
        {
            PipelineContext = null!,
            Resource = acr.Resource
        };

        var allSteps = new List<PipelineStep>();
        foreach (var annotation in pipelineStepAnnotations)
        {
            allSteps.AddRange(await annotation.CreateStepsAsync(factoryContext));
        }

        var provisionStep = allSteps.FirstOrDefault(s => s.Name == "provision-acr");
        Assert.NotNull(provisionStep);
        Assert.Contains(WellKnownPipelineTags.ProvisionInfrastructure, provisionStep.Tags);
    }

    [Fact]
    public void LoginStepDependsOnProvisionStep()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        var configAnnotations = acr.Resource.Annotations.OfType<PipelineConfigurationAnnotation>().ToList();
        Assert.True(configAnnotations.Count >= 2);
    }

    [Fact]
    public async Task WithPurgeTask_GeneratesCorrectBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 1 * * *", ago: TimeSpan.FromDays(7), keep: 5);

        var (_, bicep) = await GetManifestWithBicep(acr.Resource);

        await Verify(bicep, "bicep");
    }

    [Fact]
    public async Task WithPurgeTask_ZeroAgo_MatchesDefaultCountRetention()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 1 * * *", ago: TimeSpan.Zero);
        using var defaultBuilder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var defaultAcr = defaultBuilder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 1 * * *");

        var (_, bicep) = await GetManifestWithBicep(acr.Resource);
        var (_, defaultBicep) = await GetManifestWithBicep(defaultAcr.Resource);

        Assert.Equal(defaultBicep, bicep);
    }

    [Fact]
    public async Task WithPurgeTask_MultipleTasks_GeneratesUniqueNames()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 1 * * *", filter: "app1:.*", keep: 3)
            .WithPurgeTask("0 2 * * 0", filter: "app2:.*", ago: TimeSpan.FromDays(30), keep: 10);

        var (_, bicep) = await GetManifestWithBicep(acr.Resource);

        await Verify(bicep, "bicep");
    }

    [Fact]
    public async Task WithPurgeTask_CustomTaskName_UsedInBicep()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 3 * * *", taskName: "myCustomPurge");

        var (_, bicep) = await GetManifestWithBicep(acr.Resource);

        await Verify(bicep, "bicep");
    }

    [Theory]
    [InlineData("bad cron")]
    [InlineData("")]
    [InlineData("  ")]
    public void WithPurgeTask_InvalidSchedule_Throws(string schedule)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        Assert.ThrowsAny<ArgumentException>(() => acr.WithPurgeTask(schedule));
    }

    [Fact]
    public void WithPurgeTask_NullSchedule_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        Assert.ThrowsAny<ArgumentException>(() => acr.WithPurgeTask(null!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void WithPurgeTask_InvalidKeep_Throws(int keep)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        Assert.Throws<ArgumentOutOfRangeException>(() => acr.WithPurgeTask("0 1 * * *", keep: keep));
    }

    [Theory]
    [InlineData("-00:00:01")]
    [InlineData("00:00:01")]
    [InlineData("00:00:59")]
    public void WithPurgeTask_InvalidAgo_Throws(string ago)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => acr.WithPurgeTask("0 1 * * *", ago: TimeSpan.Parse(ago)));
        Assert.Equal("ago", exception.ParamName);
    }

    [Fact]
    public async Task WithPurgeTask_DuplicateTaskName_Throws()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 1 * * *", taskName: "myPurge")
            .WithPurgeTask("0 2 * * *", taskName: "myPurge");

        await Assert.ThrowsAsync<ArgumentException>(async () => await GetManifestWithBicep(acr.Resource));
    }

    [Fact]
    public async Task WithPurgeTask_WithHoursAndMinutesAgo_FormatsCorrectly()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr")
            .WithPurgeTask("0 0 * * *", ago: new TimeSpan(2, 3, 6, 0));

        var (_, bicep) = await GetManifestWithBicep(acr.Resource);

        await Verify(bicep, "bicep");
    }

    [Fact]
    public void GetAzureContainerRegistry_ReturnsRegistryFromEnvironment()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var acr = builder.AddAzureContainerRegistry("acr");
        var env = builder.AddAzureContainerAppEnvironment("env")
                         .WithAzureContainerRegistry(acr);

        var registryBuilder = env.GetAzureContainerRegistry();

        Assert.Same(acr.Resource, registryBuilder.Resource);
    }

    [Fact]
    public void GetAzureContainerRegistry_ReturnsDefaultRegistryWhenNoExplicitRegistry()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

        var env = builder.AddAzureContainerAppEnvironment("env");

        var registryBuilder = env.GetAzureContainerRegistry();

        Assert.NotNull(registryBuilder.Resource);
        Assert.IsType<AzureContainerRegistryResource>(registryBuilder.Resource);
    }

    [Fact]
    public void GetAzureContainerRegistry_ThrowWhenExplicitNoRegistry()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
        var registry = builder.AddContainerRegistry("ghcr", "ghcr.io", "owner/repo");

        var env = builder.AddAzureContainerAppEnvironment("env")
            .WithContainerRegistry(registry);
#pragma warning restore ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

        Assert.Throws<InvalidOperationException>(() => env.GetAzureContainerRegistry());
    }

    private sealed class Project : IProjectMetadata
    {
        public string ProjectPath => "project";
    }
}
