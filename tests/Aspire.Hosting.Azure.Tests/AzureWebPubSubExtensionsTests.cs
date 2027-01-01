// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retain legacy ProjectResource Azure publishing/provisioning contracts with synthetic metadata.
#pragma warning disable ASPIREAZURE003
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;
using Azure.Provisioning.WebPubSub;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Aspire.Hosting.Utils.AzureManifestUtils;

namespace Aspire.Hosting.Azure.Tests;

public class AzureWebPubSubExtensionsTests(ITestOutputHelper output)
{
    [Fact]
    public void InvalidWebPubSubHubNameThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");
        var ex = Assert.Throws<ArgumentException>(() => wps.AddHub("a_b_c"));
        Assert.StartsWith("Resource name 'a_b_c' is invalid.", ex.Message);
    }

    [Fact]
    public async Task AddWebPubSubHubNameWithSpecialChars()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        WebPubSubHub? realHub = null;
        var wps = builder.AddAzureWebPubSub("wps1");
        var hubName = "a-b-c";
        var callbackBase = builder.AddParameter("callbackBase");
        var hub = wps.AddHub(hubName)
            .AddEventHandler($"{callbackBase}/eventhandler/{{event}}")
            .ConfigureInfrastructure(infrastructure =>
            {
                realHub = infrastructure.GetProvisionableResources().OfType<WebPubSubHub>().Single();
            });

        Assert.Equal(hubName, hub.Resource.Name);
        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        Assert.NotNull(realHub);
        Assert.Equal(hubName, realHub.Name.Value);
        Assert.Equal("a_b_c", realHub.BicepIdentifier);
        Assert.Equal("{callbackBase.value}/eventhandler/{event}", manifest["params"]!["a_b_c_url_0"]!.ToString());
        Assert.Contains("param a_b_c_url_0 string", bicep, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddAzureWebPubSubHubWorks()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc");

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "Endpoint={wps1.outputs.endpoint};Hub=abc",
              "path": "abc.module.bicep",
              "params": {
                "wps1_outputs_name": "{wps1.outputs.name}"
              }
            }
            """;

        // The service module does not declare hubs; each hub is its own module.
        var wpsManifest = await AzureManifestUtils.GetManifestWithBicep(wps.Resource);
        var hubManifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        var manifestString = hubManifest.ManifestNode.ToString();
        output.WriteLine(manifestString);
        output.WriteLine(hubManifest.BicepText);

        Assert.Equal(expectedManifest, manifestString);
        Assert.Contains(hub.Resource, builder.Resources);
        Assert.Same(wps.Resource, hub.Resource.Parent);
        Assert.Equal([wps.Resource], hub.Resource.GetAzureReferences());
        await Verify(wpsManifest.BicepText, extension: "bicep")
            .AppendContentAsFile(hubManifest.BicepText, "bicep");
    }

    [Fact]
    public void AddAzureWebPubSub_HasCorrectConnectionExpressions()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc");
        var otherHub = wps.AddHub("def", "hij");

        Assert.Equal("{wps1.outputs.endpoint}", wps.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=abc", hub.Resource.ConnectionStringExpression.ValueExpression);
        // Uses hub name instead of resource name since it was explicitly provided
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=hij", otherHub.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task AddWebPubSubWithHubConfigure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var hubName = "abc";
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub(hubName).ConfigureInfrastructure(infrastructure =>
        {
            var hub = infrastructure.GetProvisionableResources().OfType<WebPubSubHub>().Single();
            hub.Properties.AnonymousConnectPolicy = "allow";
        });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        output.WriteLine(manifest.BicepText);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddAzureWebPubSubHubWithEventHandlerExpressionWorks()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true).WithHttpsEndpoint();
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/");

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "Endpoint={wps1.outputs.endpoint};Hub=abc",
              "path": "abc.module.bicep",
              "params": {
                "wps1_outputs_name": "{wps1.outputs.name}",
                "abc_url_0": "{serviceA.bindings.https.url}/eventhandler/"
              }
            }
            """;

        var manifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        var manifestString = manifest.ManifestNode.ToString();
        output.WriteLine(manifestString);
        output.WriteLine(manifest.BicepText);

        Assert.Equal(expectedManifest, manifestString);
        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task EventHandlerEndpointHubIsProvisionedAfterComputeInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var environment = builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints()
            .WithComputeEnvironment(environment);
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        wps.AddHub("literal").AddEventHandler($"https://example.com/eventhandler/{{event}}");
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var containerApp = (AzureProvisioningResource)serviceA.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget;

        var (wpsManifest, wpsBicep) = await AzureManifestUtils.GetManifestWithBicep(wps.Resource, skipPreparer: true);
        var (handlersManifest, handlersBicep) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);
        var (_, containerAppBicep) = await AzureManifestUtils.GetManifestWithBicep(containerApp, skipPreparer: true);

        // The app's deployed URL, not a prediction, and a dependency on both the service and the app.
        Assert.Equal("{wps1.outputs.name}", handlersManifest["params"]!["wps1_outputs_name"]!.ToString());
        Assert.Equal("{serviceA-containerapp.outputs.https_url}/eventhandler/{event}", handlersManifest["params"]!["abc_url_0"]!.ToString());
        Assert.Equal([containerApp, wps.Resource], handlers.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));

        await Verify(wpsBicep, "bicep")
            .AppendContentAsFile(handlersBicep, "bicep")
            .AppendContentAsFile(containerAppBicep, "bicep");
    }

    [Fact]
    public async Task EventHandlersCallingSameEndpointShareOneDeployedUrlOutput()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var wps = builder.AddAzureWebPubSub("wps1");
        var chat = wps.AddHub("chat")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/chat/{{event}}")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/chat2/{{event}}");
        var notifications = wps.AddHub("notifications")
            .AddEventHandler($"{serviceA.GetEndpoint("https").Property(EndpointProperty.Url)}/notifications/{{event}}");
        serviceA.WithReference(chat).WithReference(notifications);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var annotation = Assert.Single(serviceA.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>());
        Assert.Equal("https", annotation.EndpointName);

        var containerApp = (AzureProvisioningResource)serviceA.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget;
        var (_, containerAppBicep) = await AzureManifestUtils.GetManifestWithBicep(containerApp, skipPreparer: true);
        Assert.Single(containerAppBicep.Split('\n'), line => line.StartsWith("output https_url ", StringComparison.Ordinal));

        var (chatManifest, _) = await AzureManifestUtils.GetManifestWithBicep(chat.Resource, skipPreparer: true);
        var (notificationsManifest, _) = await AzureManifestUtils.GetManifestWithBicep(notifications.Resource, skipPreparer: true);
        Assert.Equal("{serviceA-containerapp.outputs.https_url}/chat2/{event}", chatManifest["params"]!["chat_url_1"]!.ToString());
        Assert.Equal("{serviceA-containerapp.outputs.https_url}/notifications/{event}", notificationsManifest["params"]!["notifications_url_0"]!.ToString());
    }

    [Fact]
    public async Task EventHandlerUsingEndpointHostDoesNotRequestDeployedUrl()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        builder.AddAzureWebPubSub("wps1").AddHub("chat")
            .AddEventHandler($"https://{serviceA.GetEndpoint("https").Property(EndpointProperty.Host)}/chat/{{event}}");

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Empty(serviceA.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>());
    }

    [Fact]
    public async Task EventHandlerWithParameterUrlDoesNotDependOnApp()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var callbackBase = builder.AddParameter("callbackBase");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler($"{callbackBase}/eventhandler/{{event}}");
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var (hubManifest, _) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource, skipPreparer: true);

        Assert.Empty(serviceA.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>());
        Assert.Equal("{callbackBase.value}/eventhandler/{event}", hubManifest["params"]!["abc_url_0"]!.ToString());
        Assert.Equal([wps.Resource], hub.Resource.GetAzureReferences());
    }

    [Fact]
    public async Task ReferencingHubAssignsRolesOnService()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc");
        builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var roles = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name.StartsWith("serviceA-roles-", StringComparison.Ordinal));
        Assert.Equal("serviceA-roles-wps1", roles.Name);

        var (_, rolesBicep) = await AzureManifestUtils.GetManifestWithBicep(roles, skipPreparer: true);
        await Verify(rolesBicep, extension: "bicep");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmulatedServiceHubsAreNotProvisioned(bool addHubFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");
        IResourceBuilder<AzureWebPubSubHubResource> hub;
        if (addHubFirst)
        {
            hub = wps.AddHub("abc");
            wps.RunAsEmulator();
        }
        else
        {
            wps.RunAsEmulator();
            hub = wps.AddHub("abc");
        }

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.True(hub.Resource.IsEmulator());
        Assert.Contains(hub.Resource, model.Resources);
        Assert.Empty(AzureResourcePreparer.GetAzureResourcesFromAppModel(model));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EventHandlerHubModuleUsesServiceScope(bool existing)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var wps = builder.AddAzureWebPubSub("wps1");
        if (existing)
        {
            wps.PublishAsExisting(builder.AddParameter("wpsName"), builder.AddParameter("wpsRg"));
        }
        else
        {
            wps.ConfigureInfrastructure(infrastructure => infrastructure.AspireResource.Scope = new AzureBicepResourceScope("other-rg"));
        }

        var hub = wps.AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);

        Assert.Equal(existing ? "{wpsRg.value}" : "other-rg", manifest["scope"]!["resourceGroup"]!.ToString());
        Assert.Equal(wps.Resource.Scope, handlers.Scope);
        Assert.DoesNotContain("scope:", bicep, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingHubIsReferencedUnderExistingService()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var wps = builder.AddAzureWebPubSub("wps1")
            .PublishAsExisting(builder.AddParameter("wpsName"), builder.AddParameter("wpsRg"));
        var hub = wps.AddHub("abc", "existinghub").PublishAsExisting("existinghub", resourceGroup: null);

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);

        Assert.Equal("{wpsRg.value}", manifest["scope"]!["resourceGroup"]!.ToString());
        await Verify(bicep, extension: "bicep");
    }

    [Fact]
    public async Task ExistingHubWithEventHandlersThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var hub = builder.AddAzureWebPubSub("wps1")
            .AddHub("abc")
            .AddEventHandler($"https://example.com/eventhandler/{{event}}")
            .PublishAsExisting("existinghub", resourceGroup: null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => AzureManifestUtils.GetManifestWithBicep(hub.Resource));
        Assert.Equal(
            "Web PubSub hub 'abc' is configured as an existing resource and cannot also configure event handlers. " +
            "Remove the event handlers or configure them on the existing hub directly.",
            ex.Message);
    }

    [Theory]
    [InlineData("aca", "serviceA-containerapp")]
    [InlineData("appservice", "serviceA-website")]
    public async Task EventHandlerHubModuleProvisioningDependsOnReferencedApp(string computeEnvironment, string deploymentTarget)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "inspect");
        if (computeEnvironment == "aca")
        {
            builder.AddAzureContainerAppEnvironment("env");
        }
        else
        {
            builder.AddAzureAppServiceEnvironment("env");
        }

        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var hub = builder.AddAzureWebPubSub("wps1").AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        serviceA.WithReference(hub);

        IReadOnlyList<PipelineStep> steps = [];
        builder.Pipeline.AddStep("inspect", _ => Task.CompletedTask);
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            steps = context.Steps.ToArray();
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        await app.Services.GetRequiredService<IDistributedApplicationPipeline>().ExecuteAsync(
            new PipelineContext(app.Services.GetRequiredService<DistributedApplicationModel>(),
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), app.Services,
                NullLogger.Instance, TestContext.Current.CancellationToken));

        // The module's Bicep is cached before deployment targets are prepared, so the dependency on the
        // app must not rely on parameters discovered from that template.
        var hubStep = steps.Single(step => step.Name == "provision-abc");
        Assert.Contains($"provision-{deploymentTarget}", hubStep.DependsOnSteps);
        Assert.Contains("provision-wps1", hubStep.DependsOnSteps);

        // The app references the hub but depends only on the service: wps1 -> app -> abc, with no cycle.
        var appStep = steps.Single(step => step.Name == $"provision-{deploymentTarget}");
        Assert.Contains("provision-wps1", GetTransitiveDependencies(steps, appStep));
        Assert.DoesNotContain("provision-abc", GetTransitiveDependencies(steps, appStep));
    }

    [Fact]
    public async Task EventHandlerHubModuleProvisioningDependsOnOriginAppForExplicitFrontDoorUrl()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "inspect");
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var frontDoor = builder.AddAzureFrontDoor("frontdoor").WithOrigin(serviceA);
        var hub = builder.AddAzureWebPubSub("wps1").AddHub("abc")
            .AddEventHandler($"{frontDoor.Resource.GetEndpointUrl(serviceA.Resource.Name)}/eventhandler/{{event}}");
        serviceA.WithReference(hub);

        IReadOnlyList<PipelineStep> steps = [];
        builder.Pipeline.AddStep("inspect", _ => Task.CompletedTask);
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            steps = context.Steps.ToArray();
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        await app.Services.GetRequiredService<IDistributedApplicationPipeline>().ExecuteAsync(
            new PipelineContext(app.Services.GetRequiredService<DistributedApplicationModel>(),
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), app.Services,
                NullLogger.Instance, TestContext.Current.CancellationToken));

        var hubStep = steps.Single(step => step.Name == "provision-abc");
        Assert.Contains("provision-serviceA-containerapp", hubStep.DependsOnSteps);
        Assert.Contains("provision-frontdoor", GetTransitiveDependencies(steps, hubStep));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitDeployedUrlAnnotationAddedAfterEventHandlerIsUsed(bool multipleFrontDoors)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var ingress = builder.AddBicepTemplateString("ingress", "output url string = 'https://ingress.example'");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        if (multipleFrontDoors)
        {
            builder.AddAzureFrontDoor("first").WithOrigin(serviceA);
            builder.AddAzureFrontDoor("second").WithOrigin(serviceA);
        }

        var hub = builder.AddAzureWebPubSub("wps1").AddHub("abc")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        serviceA.WithReference(hub);
        serviceA.WithAnnotation(new AzureDeployedEndpointUrlAnnotation("https")
        {
            Url = new BicepOutputReference("url", ingress.Resource)
        });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var annotation = Assert.Single(serviceA.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>());
        Assert.Same(ingress.Resource, annotation.Url?.Resource);
        var (manifest, _) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource, skipPreparer: true);
        Assert.Equal("{ingress.outputs.url}/eventhandler/{event}", manifest["params"]!["abc_url_0"]!.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FrontDoorPreservesExplicitDeployedUrlForAnotherOrigin(bool sameProfile)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var serviceB = builder.AddProject<ProjectA>("serviceB", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var frontDoor = builder.AddAzureFrontDoor("frontdoor").WithOrigin(serviceA);
        var selected = sameProfile ? frontDoor : builder.AddAzureFrontDoor("other");
        selected.WithOrigin(serviceB);
        var explicitUrl = selected.Resource.GetEndpointUrl(serviceB.Resource.Name);
        serviceA.WithAnnotation(new AzureDeployedEndpointUrlAnnotation("https") { Url = explicitUrl });
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/callbacks");
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var annotation = Assert.Single(serviceA.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>());
        Assert.Same(explicitUrl, annotation.Url);
        var (manifest, _) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource, skipPreparer: true);
        Assert.Equal($"{explicitUrl.ValueExpression}/callbacks", manifest["params"]!["abc_url_0"]!.ToString());
        Assert.Equal([selected.Resource, wps.Resource], hub.Resource.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task EventHandlerUsesAppServiceDeployedUrl()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureAppServiceEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler($"{serviceA.GetEndpoint("https")}/callbacks/{{hub}}/{{event}}?source=webpubsub");
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var website = (AzureProvisioningResource)serviceA.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget;
        var (_, websiteBicep) = await AzureManifestUtils.GetManifestWithBicep(website, skipPreparer: true);
        var (manifest, handlersBicep) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);

        Assert.Equal("{serviceA-website.outputs.https_url}/callbacks/{hub}/{event}?source=webpubsub", manifest["params"]!["abc_url_0"]!.ToString());
        Assert.Equal([website, wps.Resource], handlers.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));
        await Verify(websiteBicep, "bicep").AppendContentAsFile(handlersBicep, "bicep");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EventHandlerCanDependOnFrontDoorOutput(bool explicitUrl, bool configureFrontDoorFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var frontDoor = builder.AddAzureFrontDoor("frontdoor");
        if (configureFrontDoorFirst)
        {
            frontDoor.WithOrigin(serviceA);
        }

        var wps = builder.AddAzureWebPubSub("wps1");
        var url = explicitUrl
            ? ReferenceExpression.Create($"{frontDoor.Resource.GetEndpointUrl(serviceA.Resource.Name)}/callbacks/{{event}}?source=wps")
            : ReferenceExpression.Create($"{serviceA.GetEndpoint("https")}/callbacks/{{event}}?source=wps");
        var hub = wps.AddHub("abc").AddEventHandler(url);
        serviceA.WithReference(hub);
        if (!configureFrontDoorFirst)
        {
            frontDoor.WithOrigin(serviceA);
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var (manifest, _) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);
        Assert.Equal("{frontdoor.outputs.serviceA_endpointUrl}/callbacks/{event}?source=wps", manifest["params"]!["abc_url_0"]!.ToString());
        Assert.Equal([frontDoor.Resource, wps.Resource], handlers.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));

        // Front Door must still use the backend address, not resolve its origin through itself.
        Assert.All(frontDoor.Resource.GetAzureReferences(), reference => Assert.NotSame(frontDoor.Resource, reference));
        var containerApp = (AzureProvisioningResource)serviceA.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget;
        Assert.Equal([wps.Resource], containerApp.GetAzureReferences().Where(r => r == wps.Resource || r == handlers || r == frontDoor.Resource));
        Assert.Equal([frontDoor.Resource, wps.Resource], handlers.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task EventHandlerOnAnyExternalOriginEndpointUsesFrontDoorOutput(string endpointName)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpEndpoint()
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        builder.AddAzureFrontDoor("frontdoor").WithOrigin(serviceA);
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("abc").AddEventHandler(ReferenceExpression.Create($"{serviceA.GetEndpoint(endpointName)}/callbacks"));
        serviceA.WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var (manifest, _) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);
        Assert.Equal("{frontdoor.outputs.serviceA_endpointUrl}/callbacks", manifest["params"]!["abc_url_0"]!.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleIngressResourcesRequireExplicitCallbackUrl(bool explicitUrl)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var first = builder.AddAzureFrontDoor("first").WithOrigin(serviceA);
        builder.AddAzureFrontDoor("second").WithOrigin(serviceA);
        var wps = builder.AddAzureWebPubSub("wps1");
        var url = explicitUrl
            ? ReferenceExpression.Create($"{first.Resource.GetEndpointUrl(serviceA.Resource.Name)}/callbacks")
            : ReferenceExpression.Create($"{serviceA.GetEndpoint("https")}/callbacks");
        var hub = wps.AddHub("abc").AddEventHandler(url);
        serviceA.WithReference(hub);

        using var app = builder.Build();
        if (!explicitUrl)
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteBeforeStartHooksAsync(app, default));
            Assert.Contains("Configure the callback with an explicit URL", exception.ToString(), StringComparison.Ordinal);
            return;
        }

        await ExecuteBeforeStartHooksAsync(app, default);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        Assert.Equal([first.Resource, wps.Resource], handlers.GetAzureReferences().OrderBy(r => r.Name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ConfigureConstructOverridesAddEventHandler()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true).WithHttpsEndpoint();
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("ABC").AddEventHandler($"http://fake1.com");
        // Hub name is case insensitive
        wps.AddHub("abc").ConfigureInfrastructure(infrastructure =>
        {
            var hub = infrastructure.GetProvisionableResources().OfType<WebPubSubHub>().Single();
            hub.Properties.EventHandlers.Add(new WebPubSubEventHandler() { UrlTemplate = "http://fake.com" });
        });

        var manifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        output.WriteLine(manifest.BicepText);

        Assert.Equal("ABC", hub.Resource.Name);
        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task EventHandlerDeployedUrlPreservesEscapedBraces()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();

        // AppendLiteral leaves doubled braces as already escaped, so this literal evaluates to "/events/{{event}}".
        var urlBuilder = new ReferenceExpressionBuilder();
        urlBuilder.AppendValueProvider(serviceA.GetEndpoint("https"));
        urlBuilder.AppendLiteral("/events/{{{{event}}}}");
        var url = urlBuilder.Build();

        var wps = builder.AddAzureWebPubSub("wps1");
        wps.AddHub("abc").AddEventHandler(url);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var handlers = Assert.Single(model.Resources.OfType<AzureWebPubSubHubResource>(), r => r.Name == "abc");
        var (handlersManifest, _) = await AzureManifestUtils.GetManifestWithBicep(handlers, skipPreparer: true);

        Assert.Equal("{serviceA.bindings.https.url}/events/{{event}}", url.ValueExpression);
        Assert.Equal("{serviceA-containerapp.outputs.https_url}/events/{{event}}", handlersManifest["params"]!["abc_url_0"]!.ToString());
    }

    [Fact]
    public async Task AddEventHandlerWithLiteralUrlTemplateKeepsPlaceholders()
    {
        // A URL template without references is written to Bicep as a literal. Its {hub} and {event}
        // placeholders must keep single braces, whether the expression comes from ReferenceExpression.Create
        // or from ReferenceExpressionBuilder, which polyglot app hosts use.
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var urlBuilder = new ReferenceExpressionBuilder();
        urlBuilder.AppendLiteral("http://fake2.com/events/{hub}/{event}");

        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("hub1")
            .AddEventHandler($"http://fake1.com/events/{{hub}}/{{event}}")
            .AddEventHandler(urlBuilder.Build());

        var manifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        output.WriteLine(manifest.BicepText);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddEventHandlerWithConditionalUrlUsesParameter()
    {
        // A conditional expression has no manifest expressions either, but it is not a literal:
        // its URL must be passed as a parameter, not written as a URL template.
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var useProduction = builder.AddParameter("use-production");
        var url = ReferenceExpression.CreateConditional(
            useProduction.Resource,
            bool.TrueString,
            ReferenceExpression.Create($"https://prod.example.com/events"),
            ReferenceExpression.Create($"https://test.example.com/events"));

        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("hub1").AddEventHandler(url);

        var manifest = await AzureManifestUtils.GetManifestWithBicep(hub.Resource);
        output.WriteLine(manifest.BicepText);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddAzureWebPubSubHubSettings()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true).WithHttpsEndpoint();
        var url1 = "fake3.com";
        var wps = builder.AddAzureWebPubSub("wps1");
        // allow event handler set using a separate call
        // allow mulitple calls, and order matters
        var hub1 = wps.AddHub("hub1")
            .ConfigureInfrastructure(infrastructure =>
            {
                var hub = infrastructure.GetProvisionableResources().OfType<WebPubSubHub>().Single();
                hub.Properties.AnonymousConnectPolicy = "allow";
                // allow directly event handler set
                hub.Properties.EventHandlers.Add(new WebPubSubEventHandler() { UrlTemplate = "http://fake1.com" });
            })
            .AddEventHandler($"http://fake2.com", "event1", authSettings: new UpstreamAuthSettings())
            .AddEventHandler($"http://{url1}", systemEvents: ["connect"], authSettings: new UpstreamAuthSettings { AuthType = UpstreamAuthType.ManagedIdentity, ManagedIdentityResource = "abc" });
        var hub2 = wps.AddHub("hub2")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/hub/eventhandler1")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler2")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler3", "event1", ["connect", "connected"]);

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "Endpoint={wps1.outputs.endpoint};Hub=hub2",
              "path": "hub2.module.bicep",
              "params": {
                "wps1_outputs_name": "{wps1.outputs.name}",
                "hub2_url_0": "{serviceA.bindings.https.url}/hub/eventhandler1",
                "hub2_url_1": "{serviceA.bindings.https.url}/eventhandler2",
                "hub2_url_2": "{serviceA.bindings.https.url}/eventhandler3"
              }
            }
            """;

        var hub1Manifest = await AzureManifestUtils.GetManifestWithBicep(hub1.Resource);
        var hub2Manifest = await AzureManifestUtils.GetManifestWithBicep(hub2.Resource);
        var manifestString = hub2Manifest.ManifestNode.ToString();
        output.WriteLine(manifestString);

        Assert.Equal(expectedManifest, manifestString);
        await Verify(hub1Manifest.BicepText, extension: "bicep")
            .AppendContentAsFile(hub2Manifest.BicepText, "bicep");
    }

    [Fact]
    public void AddHub_WithDifferentNameAndHubName_SetsPropertiesCorrectly()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");

        var hub1 = wps.AddHub("hub1");
        var hub2 = wps.AddHub("resource2", "hub2");
        var hub3 = wps.AddHub("hub3", "hub3");
        var hub4 = wps.AddHub("hub4", null);

        Assert.Equal("hub1", hub1.Resource.Name);
        Assert.Equal("resource2", hub2.Resource.Name);
        Assert.Equal("hub3", hub3.Resource.Name);
        Assert.Equal("hub4", hub4.Resource.Name);

        Assert.Equal("hub1", hub1.Resource.HubName);
        Assert.Equal("hub2", hub2.Resource.HubName);
        Assert.Equal("hub3", hub3.Resource.HubName);
        Assert.Equal("hub4", hub4.Resource.HubName);

        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=hub1", hub1.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=hub2", hub2.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=hub3", hub3.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub=hub4", hub4.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public void AddHub_CalledTwiceWithSameHubName_ReturnsSameResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");

        // Call AddHub twice with the same hub name but different resource names
        var hub1 = wps.AddHub("resource1", "same-hub");
        var hub2 = wps.AddHub("resource2", "same-hub");

        // Verify both calls return the same hub resource (only the first one is registered)
        Assert.Same(hub1.Resource, hub2.Resource);
        Assert.Equal("resource1", hub1.Resource.Name);
        Assert.Equal("same-hub", hub1.Resource.HubName);
    }

    [Fact]
    public async Task AddDefaultAzureWebPubSub()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1");

        wps.Resource.Outputs["endpoint"] = "https://mywebpubsubendpoint";

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "{wps1.outputs.endpoint}",
              "path": "wps1.module.bicep"
            }
            """;

        var connectionStringResource = (IResourceWithConnectionString)wps.Resource;

        Assert.Equal("https://mywebpubsubendpoint", await connectionStringResource.GetConnectionStringAsync());

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var manifest = await GetManifestWithBicep(model, wps.Resource);

        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString());

        Assert.Equal("wps1", wps.Resource.Name);
        await Verify(manifest.BicepText, extension: "bicep");

        var wpsRoles = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "wps1-roles");
        var wpsRolesManifest = await GetManifestWithBicep(wpsRoles, skipPreparer: true);
        var expectedBicep = """
            @description('The location for the resource(s) to be deployed.')
            param location string = resourceGroup().location

            param wps1_outputs_name string

            param principalType string

            param principalId string

            resource wps1 'Microsoft.SignalRService/webPubSub@2024-03-01' existing = {
              name: wps1_outputs_name
            }

            resource wps1_WebPubSubServiceOwner 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
              name: guid(wps1.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '12cf5a90-567b-43ae-8102-96cf46c7d9b4'))
              properties: {
                principalId: principalId
                roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '12cf5a90-567b-43ae-8102-96cf46c7d9b4')
                principalType: principalType
              }
              scope: wps1
            }
            """;
        Assert.Equal(expectedBicep, wpsRolesManifest.BicepText);
    }

    [Fact]
    public async Task AddAzureWebPubSubWithParameters()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var wps = builder.AddAzureWebPubSub("wps1")
        .WithParameter("sku", "Standard_S1")
        .WithParameter("capacity", 2);

        wps.Resource.Outputs["endpoint"] = "https://mywebpubsubendpoint";

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "{wps1.outputs.endpoint}",
              "path": "wps1.module.bicep",
              "params": {
                "sku": "Standard_S1",
                "capacity": 2
              }
            }
            """;
        var manifest = await AzureManifestUtils.GetManifestWithBicep(wps.Resource);
        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString());

        Assert.Equal("wps1", wps.Resource.Name);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public void AddAsExistingResource_ShouldBeIdempotent_ForAzureWebPubSubResource()
    {
        // Arrange
        var webPubSubResource = new AzureWebPubSubResource("test-webpubsub", _ => { });
        var infrastructure = new AzureResourceInfrastructure(webPubSubResource, "test-webpubsub");

        // Act - Call AddAsExistingResource twice
        var firstResult = webPubSubResource.AddAsExistingResource(infrastructure);
        var secondResult = webPubSubResource.AddAsExistingResource(infrastructure);

        // Assert - Both calls should return the same resource instance, not duplicates
        Assert.Same(firstResult, secondResult);
    }

    [Fact]
    public async Task AddAsExistingResource_RespectsExistingAzureResourceAnnotation_ForAzureWebPubSubResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var existingName = builder.AddParameter("existing-webpubsub-name");
        var existingResourceGroup = builder.AddParameter("existing-webpubsub-rg");

        var webPubSub = builder.AddAzureWebPubSub("test-webpubsub")
            .AsExisting(existingName, existingResourceGroup);

        var module = builder.AddAzureInfrastructure("mymodule", infra =>
        {
            _ = webPubSub.Resource.AddAsExistingResource(infra);
        });

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(module.Resource, skipPreparer: true);

        await Verify(manifest.ToString(), "json")
             .AppendContentAsFile(bicep, "bicep");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EventHandlerHubModuleProvisioningDependsOnOriginSelectedByExplicitDeployedUrl(bool sameProfile)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "inspect");
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var serviceB = builder.AddProject<ProjectA>("serviceB", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var frontDoorA = builder.AddAzureFrontDoor("frontdoora").WithOrigin(serviceA);
        var frontDoorB = sameProfile ? frontDoorA.WithOrigin(serviceB) : builder.AddAzureFrontDoor("frontdoorb").WithOrigin(serviceB);
        var hub = builder.AddAzureWebPubSub("wps1").AddHub("abc")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        serviceA.WithReference(hub);
        serviceA.WithAnnotation(new AzureDeployedEndpointUrlAnnotation("https")
        {
            Url = frontDoorB.Resource.GetEndpointUrl(serviceB.Resource.Name)
        });

        IReadOnlyList<PipelineStep> steps = [];
        builder.Pipeline.AddStep("inspect", _ => Task.CompletedTask);
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            steps = context.Steps.ToArray();
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        await app.Services.GetRequiredService<IDistributedApplicationPipeline>().ExecuteAsync(
            new PipelineContext(app.Services.GetRequiredService<DistributedApplicationModel>(),
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), app.Services,
                NullLogger.Instance, TestContext.Current.CancellationToken));

        var hubStep = steps.Single(step => step.Name == "provision-abc");
        Assert.Contains("provision-serviceA-containerapp", hubStep.DependsOnSteps);
        Assert.Contains("provision-serviceB-containerapp", hubStep.DependsOnSteps);
        Assert.Contains($"provision-{frontDoorB.Resource.Name}", hubStep.DependsOnSteps);
    }

    [Fact]
    public async Task HostOnlyEventHandlerDoesNotDependOnOriginSelectedByExplicitDeployedUrl()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "inspect");
        builder.AddAzureContainerAppEnvironment("env");
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        var serviceB = builder.AddProject<ProjectA>("serviceB", o => o.ExcludeLaunchProfile = true)
            .WithHttpsEndpoint()
            .WithExternalHttpEndpoints();
        builder.AddAzureFrontDoor("frontdoora").WithOrigin(serviceA);
        var frontDoorB = builder.AddAzureFrontDoor("frontdoorb").WithOrigin(serviceB);
        var webPubSub = builder.AddAzureWebPubSub("wps1");
        var urlHub = webPubSub.AddHub("url")
            .AddEventHandler($"{serviceA.GetEndpoint("https")}/eventhandler/{{event}}");
        var hostHub = webPubSub.AddHub("host")
            .AddEventHandler($"https://{serviceA.GetEndpoint("https").Property(EndpointProperty.HostAndPort)}/eventhandler/{{event}}");
        serviceA.WithReference(urlHub).WithReference(hostHub);
        serviceA.WithAnnotation(new AzureDeployedEndpointUrlAnnotation("https")
        {
            Url = frontDoorB.Resource.GetEndpointUrl(serviceB.Resource.Name)
        });

        IReadOnlyList<PipelineStep> steps = [];
        builder.Pipeline.AddStep("inspect", _ => Task.CompletedTask);
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            steps = context.Steps.ToArray();
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);
        await app.Services.GetRequiredService<IDistributedApplicationPipeline>().ExecuteAsync(
            new PipelineContext(app.Services.GetRequiredService<DistributedApplicationModel>(),
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), app.Services,
                NullLogger.Instance, TestContext.Current.CancellationToken));

        // Only a full-URL reference is replaced by the supplied Front Door URL, so the Host-only hub
        // still calls serviceA directly and has no reason to wait for serviceB.
        Assert.Contains("provision-serviceB-containerapp", steps.Single(step => step.Name == "provision-url").DependsOnSteps);
        var hostStep = steps.Single(step => step.Name == "provision-host");
        Assert.Contains("provision-serviceA-containerapp", hostStep.DependsOnSteps);
        Assert.DoesNotContain("provision-serviceB-containerapp", hostStep.DependsOnSteps);
    }

    private static HashSet<string> GetTransitiveDependencies(IReadOnlyList<PipelineStep> steps, PipelineStep step)
    {
        var stepsByName = steps.ToDictionary(s => s.Name);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(step.DependsOnSteps);
        while (pending.TryPop(out var name))
        {
            if (visited.Add(name) && stepsByName.TryGetValue(name, out var dependency))
            {
                foreach (var next in dependency.DependsOnSteps)
                {
                    pending.Push(next);
                }
            }
        }

        return visited;
    }

    [Fact]
    public async Task ExistingHubNameFromAnotherResourceOutputDoesNotGrantConsumersAccessToThatResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.AddAzureContainerAppEnvironment("env");
        var keyVault = builder.AddAzureKeyVault("kv");
        var wps = builder.AddAzureWebPubSub("wps1");
        var hub = wps.AddHub("chat")
            .WithAnnotation(new ExistingAzureResourceAnnotation(keyVault.GetOutput("hubName")));
        var serviceA = builder.AddProject<ProjectA>("serviceA", o => o.ExcludeLaunchProfile = true)
            .WithReference(hub);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        // The workload reads the hub name from the hub's module, so only the Web PubSub service grants access.
        var roleAssignment = Assert.Single(serviceA.Resource.Annotations.OfType<RoleAssignmentAnnotation>());
        Assert.Same(wps.Resource, roleAssignment.Target);

        var (_, hubBicep) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource, skipPreparer: true);
        await Verify(hubBicep, "bicep");
    }

    [Fact]
    public void ExcludedExistingHubReadsOutputBackedNameFromItsSource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var names = builder.AddBicepTemplateString("names", "output hubName string = 'prod-chat'");
        var hub = builder.AddAzureWebPubSub("wps1").AddHub("chat")
            .WithAnnotation(new ExistingAzureResourceAnnotation(names.GetOutput("hubName")))
            .ExcludeFromManifest();

        // An excluded hub's module isn't published, so consumers can't read the name from it.
        Assert.Equal("Endpoint={wps1.outputs.endpoint};Hub={names.outputs.hubName}", hub.Resource.ConnectionStringExpression.ValueExpression);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    private sealed class ProjectA : IProjectMetadata
    {
        public string ProjectPath => "projectA";
    }
}
#pragma warning restore CS0618
