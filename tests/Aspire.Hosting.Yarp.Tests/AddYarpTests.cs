#pragma warning disable ASPIRECERTIFICATES001

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Yarp.Tests;

public class AddYarpTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public void VerifyYarpResourceWithTargetPort()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp");
        using var app = builder.Build();

        var resource = Assert.Single(builder.Resources.OfType<YarpResource>());
        Assert.Collection(resource.Annotations.OfType<EndpointAnnotation>(),
            endpoint =>
            {
                Assert.Equal("http", endpoint.Name);
                Assert.Equal(5000, endpoint.TargetPort);
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyRunEnvVariablesAreSet(bool containerCertificateSupport)
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        // Report that developer certificates won't support container scenarios
        var testProvider = new TestServiceProvider();
        testProvider.AddService<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            containerCertificateSupport,
            trustCertificate: true,
            tlsTerminate: false));
        testProvider.AddService(new DistributedApplicationOptions());
        testProvider.AddService(Options.Create(new DcpOptions()));

        var yarp = builder.AddYarp("yarp");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Run, testProvider);

        Assert.Contains("OTEL_EXPORTER_OTLP_ENDPOINT", env);
        Assert.Contains("OTEL_EXPORTER_OTLP_PROTOCOL", env);
        Assert.Contains("ASPNETCORE_ENVIRONMENT", env);

        if (containerCertificateSupport)
        {
            Assert.DoesNotContain("YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE", env);
        }
        else
        {
            Assert.Contains("YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE", env);
        }
    }

    [Fact]
    public async Task VerifyPublishEnvVariablesAreSet()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var yarp = builder.AddYarp("yarp");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_ENDPOINT", env);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_PROTOCOL", env);
        Assert.Contains("ASPNETCORE_ENVIRONMENT", env);

        Assert.DoesNotContain("YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE", env);
    }

    [Fact]
    public void VerifyResourceRouteDestinationUsesLatestEndpointScheme()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var backend = builder.AddResource(new TestServiceDiscoveryResource("backend"))
            .WithHttpEndpoint();

        var yarp = builder.AddYarp("yarp")
            .WithConfiguration(config =>
            {
                config.AddRoute("/api/{**catchall}", backend);
            });

        backend.WithEndpoint("http", endpoint => endpoint.UriScheme = "https");

        var env = new Dictionary<string, object>();
        YarpEnvConfigGenerator.PopulateEnvVariables(env, yarp.Resource.Routes, yarp.Resource.Clusters);

        var address = Assert.Contains("REVERSEPROXY__CLUSTERS__cluster_backend__DESTINATIONS__destination1__ADDRESS", env);
        Assert.Equal("https://backend", address);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run, "http://backend:3101", "http://backend:3102")]
    [InlineData(DistributedApplicationOperation.Publish, "{backend.bindings.public.url}", "{backend.bindings.internal.url}")]
    public async Task VerifyContainerHostedYarpReferencesDistinctNamedEndpoints(
        DistributedApplicationOperation operation, string publicAddress, string internalAddress)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation);
        var backend = AddBackendWithNamedEndpoints(builder);

        var yarp = builder.AddYarp("yarp").WithConfiguration(config =>
        {
            config.AddRoute("/public/{**catchall}", backend.GetEndpoint("public"));
            config.AddRoute("/internal/{**catchall}", backend.GetEndpoint("internal"));
        });

        using var app = builder.Build();
        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, operation, app.Services);

        var publicClusterId = env["REVERSEPROXY__ROUTES__route0__CLUSTERID"];
        var internalClusterId = env["REVERSEPROXY__ROUTES__route1__CLUSTERID"];
        Assert.Equal("cluster_backend", publicClusterId);
        Assert.NotEqual(publicClusterId, internalClusterId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("http://_public.backend", env[$"REVERSEPROXY__CLUSTERS__{publicClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("http://_internal.backend", env[$"REVERSEPROXY__CLUSTERS__{internalClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal(publicAddress, env["services__backend__public__0"]);
        Assert.Equal(internalAddress, env["services__backend__internal__0"]);
    }

    [Theory]
    [InlineData("resource", false)]
    [InlineData("resource", true)]
    [InlineData("explicit", false)]
    [InlineData("explicit", true)]
    [InlineData("string", false)]
    [InlineData("string", true)]
    public void VerifyContainerHostedYarpRejectsExplicitClusterIdAlreadyInUse(string existingTarget, bool changeCase)
    {
        const string RoutePath = "/first";
        const string Destination = "http://127.0.0.1:3103";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var backend = builder.AddContainer("backend", "example").WithHttpEndpoint(name: "public", targetPort: 3101);
        var yarp = builder.AddYarp("yarp").WithConfiguration(config =>
        {
            _ = existingTarget switch
            {
                "resource" => config.AddRoute(RoutePath, backend.GetEndpoint("public")),
                "explicit" => config.AddRoute(RoutePath, config.AddCluster("backend", Destination)),
                "string" => config.AddRoute(RoutePath, Destination),
                _ => throw new ArgumentOutOfRangeException(nameof(existingTarget))
            };
        });

        var clusterName = existingTarget == "string" ? YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(RoutePath, Destination) : "backend";
        var conflictingName = changeCase ? clusterName.ToUpperInvariant() : clusterName;
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            yarp.WithConfiguration(config => config.AddCluster(conflictingName, "http://127.0.0.1:3104"));
        });
        Assert.Contains($"cluster_{conflictingName}", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyContainerHostedYarpKeepsExplicitClusterWhenStringRouteIdCollides()
    {
        const string RoutePath = "/string";
        const string Destination = "https://example.com/";
        const string ExplicitDestination = "https://explicit.example.com/";
        var explicitName = YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(RoutePath, Destination).ToUpperInvariant();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp")
            .WithConfiguration(config => config.AddRoute("/explicit", config.AddCluster(explicitName, ExplicitDestination)))
            .WithConfiguration(config => config.AddRoute(RoutePath, Destination));

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        var explicitClusterId = env["REVERSEPROXY__ROUTES__route0__CLUSTERID"];
        var automaticClusterId = env["REVERSEPROXY__ROUTES__route1__CLUSTERID"];
        Assert.Equal($"cluster_{explicitName}", explicitClusterId);
        Assert.NotEqual(explicitClusterId, automaticClusterId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ExplicitDestination, env[$"REVERSEPROXY__CLUSTERS__{explicitClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal(Destination, env[$"REVERSEPROXY__CLUSTERS__{automaticClusterId}__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run)]
    [InlineData(DistributedApplicationOperation.Publish)]
    public async Task VerifyContainerHostedYarpKeepsGeneratedClusterSeparateFromEnvironmentCluster(DistributedApplicationOperation operation)
    {
        const string IndependentClusterId = "resource_cluster1";
        const string IndependentAddress = "http://127.0.0.1:3103";
        using var builder = TestDistributedApplicationBuilder.Create(operation);
        var backend = AddBackendWithNamedEndpoints(builder);
        var yarp = builder.AddYarp("yarp")
            .WithConfiguration(config =>
            {
                config.AddRoute("/public/{**catchall}", backend.GetEndpoint("public"));
                config.AddRoute("/internal/{**catchall}", backend.GetEndpoint("internal"));
            })
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["REVERSEPROXY__ROUTES__independent__MATCH__PATH"] = "/independent";
                context.EnvironmentVariables["REVERSEPROXY__ROUTES__independent__CLUSTERID"] = IndependentClusterId;
                context.EnvironmentVariables[$"REVERSEPROXY__CLUSTERS__{IndependentClusterId}__DESTINATIONS__destination1__ADDRESS"] = IndependentAddress;
            });

        using var app = builder.Build();
        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, operation, app.Services);

        var generatedClusterId = env["REVERSEPROXY__ROUTES__route1__CLUSTERID"];
        var independentClusterId = env["REVERSEPROXY__ROUTES__independent__CLUSTERID"];
        Assert.Equal(IndependentClusterId, independentClusterId);
        Assert.NotEqual(independentClusterId, generatedClusterId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("http://_internal.backend", env[$"REVERSEPROXY__CLUSTERS__{generatedClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal(IndependentAddress, env[$"REVERSEPROXY__CLUSTERS__{independentClusterId}__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Fact]
    public async Task VerifyContainerHostedYarpPreservesSharedClusterAcrossConfigurationCalls()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var backend = builder.AddContainer("backend", "example").WithHttpEndpoint(name: "internal", targetPort: 3102);
        var yarp = builder.AddYarp("yarp")
            .WithConfiguration(config =>
            {
                var shared = config.AddCluster("Backend", "https://example.com/");
                config.AddRoute("/first", shared);
                config.AddRoute("/second", shared);
            })
            .WithConfiguration(config => config.AddRoute("/internal", backend.GetEndpoint("internal")));

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        var internalClusterId = env["REVERSEPROXY__ROUTES__route2__CLUSTERID"];
        Assert.Equal("cluster_Backend", env["REVERSEPROXY__ROUTES__route0__CLUSTERID"]);
        Assert.Equal("cluster_Backend", env["REVERSEPROXY__ROUTES__route1__CLUSTERID"]);
        Assert.NotEqual("cluster_Backend", internalClusterId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("https://example.com/", env["REVERSEPROXY__CLUSTERS__cluster_Backend__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("http://_internal.backend", env[$"REVERSEPROXY__CLUSTERS__{internalClusterId}__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Fact]
    public async Task VerifyWithStaticFilesAddsEnvironmentVariable()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        // Yarp requires an IDeveloperCertificateService in run mode when building it's environment variables.
        var testProvider = new TestServiceProvider();
        testProvider.AddService<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: false,
            trustCertificate: true,
            tlsTerminate: false));
        testProvider.AddService(new DistributedApplicationOptions());
        testProvider.AddService(Options.Create(new DcpOptions()));

        var yarp = builder.AddYarp("yarp").WithStaticFiles();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Run, testProvider);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
    }

    [Fact]
    public async Task VerifyWithStaticFilesWorksInPublishOperation()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Yarp requires an IDeveloperCertificateService in run mode when building it's environment variables.
        var testProvider = new TestServiceProvider();
        testProvider.AddService<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: false,
            trustCertificate: true,
            tlsTerminate: false));
        testProvider.AddService(new DistributedApplicationOptions());

        var yarp = builder.AddYarp("yarp").WithStaticFiles();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, testProvider);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
    }

    [Fact]
    public async Task VerifyWithStaticFilesBindMountAddsEnvironmentVariable()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        // Yarp requires an IDeveloperCertificateService in run mode when building it's environment variables.
        var testProvider = new TestServiceProvider();
        testProvider.AddService<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: false,
            trustCertificate: true,
            tlsTerminate: false));
        testProvider.AddService(new DistributedApplicationOptions());
        testProvider.AddService(Options.Create(new DcpOptions()));

        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path);

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Run, testProvider);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
    }

    [Fact]
    public async Task VerifyWithStaticFilesBindMountWorksInPublishOperation()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path);

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
    }

    [Fact]
    public void VerifyWithStaticFilesBindMountAddsContainerFileSystemAnnotationInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path);

        var annotation = Assert.Single(yarp.Resource.Annotations.OfType<ContainerFileSystemCallbackAnnotation>());
        Assert.Equal("/wwwroot", annotation.DestinationPath);
    }

    [Fact]
    public void VerifyWithStaticFilesAddsDockerfileBuildAnnotationInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path);

        var annotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(annotation.DockerfileFactory);
        Assert.Contains(workspace.Path, annotation.ContextPath);
    }

    [Fact]
    public async Task VerifyWithStaticFilesGeneratesCorrectDockerfileInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path);

        var annotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(annotation.DockerfileFactory);

        var context = new DockerfileFactoryContext
        {
            Resource = yarp.Resource,
            Services = TestServiceProvider.Instance,
            CancellationToken = CancellationToken.None
        };

        var dockerfile = await annotation.DockerfileFactory(context);

        Assert.Contains("FROM", dockerfile);
        Assert.Contains("dotnet/nightly/yarp:2.3-preview", dockerfile);
        Assert.Contains("AS yarp", dockerfile);
        Assert.Contains("WORKDIR /app", dockerfile);
        Assert.Contains("COPY . /app/wwwroot", dockerfile);
    }

    [Fact]
    public void VerifyPublishWithStaticFilesDoesNothingInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        // Create a test container resource that implements IResourceWithContainerFiles
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithImage("myimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        var yarp = builder.AddYarp("yarp").PublishWithStaticFiles(sourceContainer);

        // In run mode, PublishWithStaticFiles should not add any annotations
        Assert.Empty(yarp.Resource.Annotations.OfType<ContainerFilesDestinationAnnotation>());
        Assert.Empty(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
    }

    [Fact]
    public async Task VerifyPublishWithStaticFilesAddsEnvironmentVariableInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Create a test container resource that implements IResourceWithContainerFiles
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithImage("myimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        var yarp = builder.AddYarp("yarp").PublishWithStaticFiles(sourceContainer);

        // Verify ContainerFilesDestinationAnnotation was added
        var containerFilesAnnotation = Assert.Single(yarp.Resource.Annotations.OfType<ContainerFilesDestinationAnnotation>());
        Assert.Equal(sourceContainer.Resource, containerFilesAnnotation.Source);
        Assert.Equal("/app/wwwroot", containerFilesAnnotation.DestinationPath);

        // Verify static files environment variable was set
        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);
        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);

        // Verify DockerfileBuildAnnotation was added (instead of DockerfileBuilderCallbackAnnotation)
        Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
    }

    [Fact]
    public async Task VerifyPublishWithStaticFilesGeneratesCorrectDockerfile()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Create a test container resource that implements IResourceWithContainerFiles
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithImage("sourceimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        var yarp = builder.AddYarp("yarp").PublishWithStaticFiles(sourceContainer);

        // Get the DockerfileBuildAnnotation (added by WithDockerfileBuilder)
        var buildAnnotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(buildAnnotation.DockerfileFactory);

        using var app = builder.Build();

        var context = new DockerfileFactoryContext
        {
            Resource = yarp.Resource,
            Services = app.Services,
            CancellationToken = CancellationToken.None
        };

        var dockerfile = await buildAnnotation.DockerfileFactory(context);

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyPublishWithStaticFilesHandlesMissingSourceImageGracefully()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Create a test container resource without an image name
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        var yarp = builder.AddYarp("yarp").PublishWithStaticFiles(sourceContainer);

        // Get the DockerfileBuildAnnotation
        var buildAnnotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(buildAnnotation.DockerfileFactory);

        // Build the app to get service provider
        using var app = builder.Build();

        var context = new DockerfileFactoryContext
        {
            Resource = yarp.Resource,
            Services = app.Services,
            CancellationToken = CancellationToken.None
        };

        var dockerfile = await buildAnnotation.DockerfileFactory(context);

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyPublishWithStaticFilesGeneratesCorrectDockerfileWithMultipleContainerFiles()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Create a test container resource with multiple container file sources
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithImage("sourceimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" })
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/assets" });

        var yarp = builder.AddYarp("yarp").PublishWithStaticFiles(sourceContainer);

        // Get the DockerfileBuildAnnotation
        var buildAnnotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(buildAnnotation.DockerfileFactory);

        using var app = builder.Build();

        var context = new DockerfileFactoryContext
        {
            Resource = yarp.Resource,
            Services = app.Services,
            CancellationToken = CancellationToken.None
        };

        var dockerfile = await buildAnnotation.DockerfileFactory(context);

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyPublishWithStaticFilesGeneratesCorrectDockerfileWithMultipleSourceContainerFiles()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Create multiple test container resources with multiple container file sources
        var sourceContainer1 = builder.AddResource(new TestContainerFilesResource("source1"))
            .WithImage("sourceimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" })
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/assets" });

        var sourceContainer2 = builder.AddResource(new TestContainerFilesResource("source2"))
            .WithImage("sourceimage2")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist2" })
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/assets2" });

        var yarp = builder.AddYarp("yarp")
            .PublishWithStaticFiles(sourceContainer1)
            .PublishWithStaticFiles(sourceContainer2);

        // Get the DockerfileBuildAnnotation
        var buildAnnotation = Assert.Single(yarp.Resource.Annotations.OfType<DockerfileBuildAnnotation>());
        Assert.NotNull(buildAnnotation.DockerfileFactory);

        using var app = builder.Build();

        var context = new DockerfileFactoryContext
        {
            Resource = yarp.Resource,
            Services = app.Services,
            CancellationToken = CancellationToken.None
        };

        var dockerfile = await buildAnnotation.DockerfileFactory(context);

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyWithHostHttpsPortCreatesHttpsEndpointWithSpecifiedPort()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        builder.Services.AddSingleton<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: true,
            trustCertificate: true,
            tlsTerminate: false));

        const int httpsPort = 12345;

        var yarp = builder.AddYarp("yarp")
            .WithHttpsDeveloperCertificate()
            .WithHostHttpsPort(httpsPort);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var beforeStartEvent = new BeforeStartEvent(app.Services, model);
        await builder.Eventing.PublishAsync(beforeStartEvent);

        var httpsEndpoint = Assert.Single(yarp.Resource.Annotations.OfType<EndpointAnnotation>(), e => e.Name == "https");
        Assert.Equal(httpsPort, httpsEndpoint.Port);
        Assert.Equal("https", httpsEndpoint.UriScheme);
    }

    [Fact]
    public async Task VerifyWithHostHttpsPortDoesNotCreateHttpsEndpointWithoutCertificateConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        builder.Services.AddSingleton<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: true,
            trustCertificate: true,
            tlsTerminate: false));

        var yarp = builder.AddYarp("yarp")
            .WithHostHttpsPort(12345);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var beforeStartEvent = new BeforeStartEvent(app.Services, model);
        await builder.Eventing.PublishAsync(beforeStartEvent);

        Assert.DoesNotContain(yarp.Resource.Annotations.OfType<EndpointAnnotation>(), e => e.Name == "https");
    }

    private static IResourceBuilder<ContainerResource> AddBackendWithNamedEndpoints(IDistributedApplicationBuilder builder)
    {
        var backend = builder.AddContainer("backend", "example")
            .WithHttpEndpoint(name: "public", targetPort: 3101)
            .WithHttpEndpoint(name: "internal", targetPort: 3102);

        if (builder.ExecutionContext.IsRunMode)
        {
            // YARP resolves references on the container network. Supply the allocations DCP would normally provide.
            var network = KnownNetworkIdentifiers.DefaultAspireContainerNetwork;
            foreach (var endpoint in backend.Resource.Annotations.OfType<EndpointAnnotation>())
            {
                endpoint.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(network,
                    new AllocatedEndpoint(endpoint, "backend", endpoint.TargetPort!.Value, EndpointBindingMode.SingleAddress, networkId: network));
            }
        }

        return backend;
    }

    private sealed class TestContainerFilesResource(string name) : ContainerResource(name), IResourceWithContainerFiles
    {
    }

    private sealed class TestServiceDiscoveryResource(string name) : IResourceWithServiceDiscovery
    {
        public string Name => name;

        public ResourceAnnotationCollection Annotations { get; } = new ResourceAnnotationCollection();
    }
}