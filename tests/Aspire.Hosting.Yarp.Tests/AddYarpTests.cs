#pragma warning disable ASPIRECERTIFICATES001

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.ObjectModel;
using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;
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

    [Fact]
    public async Task VerifyContainerHostedYarpRejectsExistingGeneratedEnvironmentKey()
    {
        const string PathKey = "REVERSEPROXY__ROUTES__route0__MATCH__PATH";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp")
            .WithConfiguration(config => config.AddRoute("/api", config.AddCluster("backend", "https://example.com/")));
        var callback = yarp.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>().Last();
        var context = new EnvironmentCallbackContext(builder.ExecutionContext, yarp.Resource);

        context.EnvironmentVariables[PathKey] = "/existing";
        await Assert.ThrowsAsync<ArgumentException>(() => callback.Callback(context));
        Assert.Equal("/existing", context.EnvironmentVariables[PathKey]);
    }

    [Fact]
    public async Task VerifyProjectHostedYarpKeepsRoutesFromMultipleCalls()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var projectPath = Path.Combine(workspace.Path, "Gateway.csproj");
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var firstBackend = builder.AddResource(new TestServiceDiscoveryResource("first"))
            .WithHttpEndpoint();
        var secondBackend = builder.AddResource(new TestServiceDiscoveryResource("second"))
            .WithHttpEndpoint();

        var gateway = builder.AddDotnetProject("gateway", projectPath, options => options.ExcludeLaunchProfile = true);
        Assert.Same(gateway, gateway
            .WithYarp(yarp => yarp.AddRoute("/first/{**catchall}", firstBackend))
            .WithYarp(yarp => yarp.AddRoute("/second/{**catchall}", secondBackend)));

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/first/{**catchall}", env["REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH"]);
        Assert.Equal("/second/{**catchall}", env["REVERSEPROXY__ROUTES__aspire_route1__MATCH__PATH"]);
        var firstClusterId = env["REVERSEPROXY__ROUTES__aspire_route0__CLUSTERID"];
        var secondClusterId = env["REVERSEPROXY__ROUTES__aspire_route1__CLUSTERID"];
        Assert.NotEqual(firstClusterId, secondClusterId);
        Assert.Equal("http://first", env[$"REVERSEPROXY__CLUSTERS__{firstClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("http://second", env[$"REVERSEPROXY__CLUSTERS__{secondClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("GlobeArrowForward", Assert.Single(gateway.Resource.Annotations.OfType<ResourceIconAnnotation>()).IconName);
    }

    [Fact]
    public async Task VerifyProjectHostedYarpReferencesDistinctNamedEndpointsInRunMode()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var projectPath = Path.Combine(workspace.Path, "Gateway.csproj");
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var backend = builder.AddResource(new TestServiceDiscoveryResource("backend"))
            .WithHttpEndpoint(name: "public")
            .WithHttpEndpoint(name: "internal")
            .WithEndpoint("public", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 3101))
            .WithEndpoint("internal", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 3102));

        var gateway = builder.AddDotnetProject("gateway", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithYarp(yarp =>
            {
                yarp.AddRoute("/public/{**catchall}", backend.GetEndpoint("public"));
                yarp.AddRoute("/internal/{**catchall}", backend.GetEndpoint("internal"));
                yarp.AddRoute("/explicit/{**catchall}", yarp.AddCluster("backend_public", "https://example.com/"));
            });

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance);

        Assert.Equal("http://localhost:3101", env["services__backend__public__0"]);
        Assert.Equal("http://localhost:3102", env["services__backend__internal__0"]);
        var publicClusterId = env["REVERSEPROXY__ROUTES__aspire_route0__CLUSTERID"];
        var internalClusterId = env["REVERSEPROXY__ROUTES__aspire_route1__CLUSTERID"];
        var explicitClusterId = env["REVERSEPROXY__ROUTES__aspire_route2__CLUSTERID"];
        Assert.NotEqual(publicClusterId, internalClusterId);
        Assert.NotEqual(publicClusterId, explicitClusterId);
        Assert.Equal("aspire_cluster_backend_public", explicitClusterId);
        Assert.Equal("http://_public.backend", env[$"REVERSEPROXY__CLUSTERS__{publicClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("http://_internal.backend", env[$"REVERSEPROXY__CLUSTERS__{internalClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal("https://example.com/", env[$"REVERSEPROXY__CLUSTERS__{explicitClusterId}__DESTINATIONS__destination1__ADDRESS"]);

        // Simulate appsettings.json followed by environment variables, which use __ as the key separator.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:route0:Match:Path"] = "/local/{**catchall}",
                ["ReverseProxy:Routes:route0:ClusterId"] = "cluster_backend",
                ["ReverseProxy:Clusters:cluster_backend:Destinations:destination1:Address"] = "https://example.com/"
            })
            .AddInMemoryCollection(env.Select(pair => new KeyValuePair<string, string?>(pair.Key.Replace("__", ":", StringComparison.Ordinal), pair.Value)))
            .Build();

        Assert.Equal("/local/{**catchall}", configuration["ReverseProxy:Routes:route0:Match:Path"]);
        Assert.Equal("cluster_backend", configuration["ReverseProxy:Routes:route0:ClusterId"]);
        Assert.Equal("https://example.com/", configuration["ReverseProxy:Clusters:cluster_backend:Destinations:destination1:Address"]);
    }

    [Theory]
    [InlineData("resource", "http://backend")]
    [InlineData("endpoint", "http://backend")]
    [InlineData("external", "https://example.com/")]
    public async Task VerifyProjectHostedYarpKeepsSeparatePoliciesForTheSameTarget(string target, string address)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var backend = builder.AddResource(new TestServiceDiscoveryResource("backend")).WithHttpEndpoint();
        var external = builder.AddExternalService("external", "https://example.com/");
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithYarp(yarp =>
            {
                var first = AddCluster(yarp).WithLoadBalancingPolicy("Random");
                yarp.AddRoute("/first", first);
                yarp.AddRoute("/shared", first);
            })
            .WithYarp(yarp => yarp.AddRoute("/second", AddCluster(yarp).WithLoadBalancingPolicy("RoundRobin")));

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        var firstId = env["REVERSEPROXY__ROUTES__aspire_route0__CLUSTERID"];
        var secondId = env["REVERSEPROXY__ROUTES__aspire_route2__CLUSTERID"];
        Assert.Equal(firstId, env["REVERSEPROXY__ROUTES__aspire_route1__CLUSTERID"]);
        Assert.NotEqual(firstId, secondId);
        Assert.Equal("Random", env[$"REVERSEPROXY__CLUSTERS__{firstId}__LOADBALANCINGPOLICY"]);
        Assert.Equal("RoundRobin", env[$"REVERSEPROXY__CLUSTERS__{secondId}__LOADBALANCINGPOLICY"]);
        Assert.Equal(address, env[$"REVERSEPROXY__CLUSTERS__{firstId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal(address, env[$"REVERSEPROXY__CLUSTERS__{secondId}__DESTINATIONS__destination1__ADDRESS"]);

        YarpCluster AddCluster(IYarpConfigurationBuilder yarp) => target switch
        {
            "resource" => yarp.AddCluster(backend),
            "endpoint" => yarp.AddCluster(backend.GetEndpoint("http")),
            "external" => yarp.AddCluster(external),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
    }

    [Fact]
    public async Task VerifyProjectHostedYarpSerializesConcurrentConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true);
        var initialCallbacks = gateway.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>().Count();
        var annotations = gateway.Resource.Annotations;
        var timeout = TimeSpan.FromSeconds(30);
        var secondRouteAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var evaluationStarting = new ManualResetEventSlim();

        gateway.WithYarp(yarp =>
        {
            Assert.True(Monitor.IsEntered(annotations));
            yarp.AddRoute("/first", yarp.AddCluster("first", "https://example.com/"))
                .WithMetadata(new LockCheckingMetadata(annotations));
        });

        var evaluation = EvaluateAsync();
        var configuration = Task.Run(() => gateway.WithYarp(yarp =>
        {
            Assert.True(Monitor.IsEntered(annotations));
            var route = yarp.AddRoute("/unfinished", yarp.AddCluster("second", "https://example.com/"));
            secondRouteAdded.SetResult();
            Assert.True(evaluationStarting.Wait(timeout), "Environment evaluation did not start.");
            route.WithMatchPath("/second");
        }));

        await Task.WhenAll(configuration, evaluation).WaitAsync(timeout);
        var env = await evaluation;

        Assert.Equal(initialCallbacks + 1, annotations.OfType<EnvironmentCallbackAnnotation>().Count());
        Assert.Equal("/first", env["REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH"]);
        Assert.Equal("checked", env["REVERSEPROXY__ROUTES__aspire_route0__METADATA__lock"]);
        Assert.Equal("/second", env["REVERSEPROXY__ROUTES__aspire_route1__MATCH__PATH"]);

        async Task<Dictionary<string, string>> EvaluateAsync()
        {
            await secondRouteAdded.Task.WaitAsync(timeout).ConfigureAwait(false);
            evaluationStarting.Set();
            return await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task VerifyProjectHostedYarpComposesEnvironmentInCallbackOrder()
    {
        const string PathKey = "REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH";
        const string AddressKey = "REVERSEPROXY__CLUSTERS__aspire_cluster_backend__DESTINATIONS__destination1__ADDRESS";
        const string AppRouteKey = "REVERSEPROXY__ROUTES__appsettings__MATCH__PATH";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables.TryAdd(PathKey, "/default");
                context.EnvironmentVariables.TryAdd(AppRouteKey, "/existing");
            })
            .WithYarp(yarp => yarp.AddRoute("/generated", yarp.AddCluster("backend", "https://example.com/")))
            .WithEnvironment(AddressKey, "https://override.example.com/");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/generated", env[PathKey]);
        Assert.Equal("https://override.example.com/", env[AddressKey]);
        Assert.Equal("/existing", env[AppRouteKey]);
    }

    [Fact]
    public async Task VerifyProjectHostedYarpRejectsDuplicateExplicitClusterIds()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithYarp(yarp => yarp.AddRoute("/first", yarp.AddCluster("backend", "https://first.example.com/")))
            .WithYarp(yarp => yarp.AddRoute("/second", yarp.AddCluster("Backend", "https://second.example.com/")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance));
        Assert.Contains("aspire_cluster_Backend", exception.Message);
    }

    [Fact]
    public void VerifyProjectHostedYarpPreservesCustomIcon()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithIconName("Shield", IconVariant.Regular)
            .WithYarp(_ => { });

        var icon = Assert.Single(gateway.Resource.Annotations.OfType<ResourceIconAnnotation>());
        Assert.Equal("Shield", icon.IconName);
        Assert.Equal(IconVariant.Regular, icon.IconVariant);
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

    private sealed class TestContainerFilesResource(string name) : ContainerResource(name), IResourceWithContainerFiles
    {
    }

    private sealed class LockCheckingMetadata(object syncRoot)
        : ReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["lock"] = "checked" }),
          IEnumerable<KeyValuePair<string, string>>
    {
        IEnumerator<KeyValuePair<string, string>> IEnumerable<KeyValuePair<string, string>>.GetEnumerator()
        {
            // Check the reader's lock even if it is scheduled after the writer finishes.
            Assert.True(Monitor.IsEntered(syncRoot));
            return GetEnumerator();
        }
    }

    private sealed class TestServiceDiscoveryResource(string name) : IResourceWithServiceDiscovery
    {
        public string Name => name;

        public ResourceAnnotationCollection Annotations { get; } = new ResourceAnnotationCollection();
    }
}
