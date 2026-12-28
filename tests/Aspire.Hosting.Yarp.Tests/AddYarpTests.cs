#pragma warning disable ASPIRECERTIFICATES001

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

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
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => callback.Callback(context));
        Assert.Contains(PathKey, exception.Message);
        Assert.Equal("/existing", context.EnvironmentVariables[PathKey]);
    }

    [Fact]
    public async Task VerifyContainerHostedYarpAppendsTransformToCapturedConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp").WithConfiguration(config =>
        {
            var route = config.AddRoute("/original", "https://example.com/")
                .WithTransform(transform => transform["PathPrefix"] = "/first");
            route.WithTransform(transform =>
            {
                route.WithMatchPath("/reentrant").WithTransform(inner => inner["PathPrefix"] = "/inner");
                transform["PathPrefix"] = "/second";
            });
        });

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/original", env["REVERSEPROXY__ROUTES__route0__MATCH__PATH"]);
        Assert.Equal(new[] { "/first", "/second" }, env
            .Where(pair => pair.Key.StartsWith("REVERSEPROXY__ROUTES__route0__TRANSFORMS__", StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value));
    }

    [Fact]
    public async Task VerifyContainerHostedYarpRetainsCallerArrays()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var methods = new[] { "GET" };
        var destinations = new object[] { "https://example.com/" };
        var yarp = builder.AddYarp("yarp").WithConfiguration(config =>
            config.AddRoute("/api", config.AddCluster("backend", destinations)).WithMatchMethods(methods));

        methods[0] = "POST";
        destinations[0] = "https://changed.example.com/";

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("POST", env["REVERSEPROXY__ROUTES__route0__MATCH__METHODS__0"]);
        Assert.Equal("https://changed.example.com/", env["REVERSEPROXY__CLUSTERS__cluster_backend__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Fact]
    public void VerifyProjectHostedYarpOwnsConfigurationAndSnapshotCollections()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true);
        var metadata = new Dictionary<string, string> { ["Stage"] = "ready" };
        var transform = new Dictionary<string, string> { ["PathPrefix"] = "/prefix" };
        var methods = new[] { "GET" };
        var hosts = new[] { "example.com" };
        var headerValues = new[] { "active" };
        var destinations = new object[] { "https://example.com/" };

        gateway.WithYarp(config =>
        {
            var cluster = config.AddCluster("backend", destinations).WithMetadata(metadata);
            var route = config.AddRoute("/api", cluster).WithMetadata(metadata).WithTransforms([transform])
                .WithMatch(new RouteMatch
                {
                    Path = "/api",
                    Methods = methods,
                    Hosts = hosts,
                    Headers = [new RouteHeader { Name = "X-Test", Values = headerValues }],
                });

            metadata["Stage"] = "changed";
            transform["PathPrefix"] = "/changed";
            methods[0] = "POST";
            hosts[0] = "changed.example.com";
            headerValues[0] = "changed";
            destinations[0] = "https://changed.example.com/";

            var configuration = Assert.IsType<YarpConfigurationBuilder>(config);
            var (routes, clusters) = configuration.GetSnapshot();
            var routeSnapshot = Assert.Single(routes).RouteConfig;
            var clusterSnapshot = Assert.Single(clusters);
            Assert.Equal("ready", routeSnapshot.Metadata!["Stage"]);
            Assert.Equal("ready", clusterSnapshot.ClusterConfig.Metadata!["Stage"]);
            Assert.Equal("/prefix", Assert.Single(routeSnapshot.Transforms!)["PathPrefix"]);
            Assert.Equal(new[] { "GET" }, routeSnapshot.Match.Methods);
            Assert.Equal(new[] { "example.com" }, routeSnapshot.Match.Hosts);
            Assert.Equal(new[] { "active" }, Assert.Single(routeSnapshot.Match.Headers!).Values);
            Assert.Equal("https://example.com/", Assert.Single(clusterSnapshot.TargetSources));
            clusterSnapshot.TargetSources[0] = "https://snapshot.example.com/";
            var secondSnapshot = Assert.Single(configuration.GetSnapshot().Clusters);
            Assert.Equal("https://example.com/", Assert.Single(secondSnapshot.TargetSources));

            Assert.NotSame(route.RouteConfig.Metadata, routeSnapshot.Metadata);
            Assert.NotSame(route.RouteConfig.Transforms, routeSnapshot.Transforms);
            Assert.NotSame(Assert.Single(route.RouteConfig.Transforms!), Assert.Single(routeSnapshot.Transforms!));
            Assert.NotSame(route.RouteConfig.Match.Methods, routeSnapshot.Match.Methods);
            Assert.NotSame(route.RouteConfig.Match.Hosts, routeSnapshot.Match.Hosts);
            Assert.NotSame(Assert.Single(route.RouteConfig.Match.Headers!).Values, Assert.Single(routeSnapshot.Match.Headers!).Values);
            Assert.NotSame(cluster.ClusterConfig.Metadata, clusterSnapshot.ClusterConfig.Metadata);
            Assert.NotSame(cluster.ClusterConfig.Destinations, clusterSnapshot.ClusterConfig.Destinations);
        });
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
    public async Task VerifyProjectHostedYarpSupportsMethodsOnTheSamePathAndDestination()
    {
        const string Destination = "https://example.com/";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithYarp(yarp =>
            {
                yarp.AddRoute("/api", Destination).WithMatchMethods("GET");
                yarp.AddRoute("/api", Destination).WithMatchMethods("POST");
            });

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        const string GetRouteKey = "REVERSEPROXY__ROUTES__aspire_route0";
        const string PostRouteKey = "REVERSEPROXY__ROUTES__aspire_route1";
        Assert.Equal("/api", env[$"{GetRouteKey}__MATCH__PATH"]);
        Assert.Equal("/api", env[$"{PostRouteKey}__MATCH__PATH"]);
        Assert.Equal("GET", env[$"{GetRouteKey}__MATCH__METHODS__0"]);
        Assert.Equal("POST", env[$"{PostRouteKey}__MATCH__METHODS__0"]);
        var getClusterId = env[$"{GetRouteKey}__CLUSTERID"];
        var postClusterId = env[$"{PostRouteKey}__CLUSTERID"];
        Assert.NotEqual(getClusterId, postClusterId);
        Assert.Equal(Destination, env[$"REVERSEPROXY__CLUSTERS__{getClusterId}__DESTINATIONS__destination1__ADDRESS"]);
        Assert.Equal(Destination, env[$"REVERSEPROXY__CLUSTERS__{postClusterId}__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Fact]
    public async Task VerifyProjectHostedYarpSupportsCrossThreadNestedConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var backend = builder.AddResource(new TestServiceDiscoveryResource("backend")).WithHttpEndpoint();
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true);
        var timeout = TimeSpan.FromSeconds(10);
        using var nestedFinished = new ManualResetEventSlim();
        Task nested = Task.CompletedTask;

        try
        {
            gateway.WithYarp(yarp =>
            {
                var cluster = yarp.AddCluster(backend);
                yarp.AddRoute("/outer", cluster);
                nested = Task.Run(() =>
                {
                    try
                    {
                        gateway.WithYarp(inner => inner.AddRoute("/inner", cluster));
                    }
                    finally
                    {
                        nestedFinished.Set();
                    }
                });

                Assert.True(nestedFinished.Wait(timeout), "Nested YARP configuration did not complete.");
            });
        }
        finally
        {
            await nested.WaitAsync(timeout);
        }

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal(new[] { "aspire_route0", "aspire_route1" }, GetConfigurationIds(env.Keys, "ROUTES"));
        Assert.Equal(new[] { "aspire_resource_cluster0" }, GetConfigurationIds(env.Keys, "CLUSTERS"));
        Assert.Equal("/outer", env["REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH"]);
        Assert.Equal("/inner", env["REVERSEPROXY__ROUTES__aspire_route1__MATCH__PATH"]);
        Assert.Equal("aspire_resource_cluster0", env["REVERSEPROXY__ROUTES__aspire_route0__CLUSTERID"]);
        Assert.Equal("aspire_resource_cluster0", env["REVERSEPROXY__ROUTES__aspire_route1__CLUSTERID"]);
        Assert.Equal("http://backend", env["REVERSEPROXY__CLUSTERS__aspire_resource_cluster0__DESTINATIONS__destination1__ADDRESS"]);
    }

    [Fact]
    public async Task VerifyProjectHostedYarpSerializesConcurrentConfiguration()
    {
        const int WorkerCount = 4;
        const string DestinationPrefix = "https://example.com";
        const string SharedPath = "/shared";
        const string TransformPrefix = "REVERSEPROXY__ROUTES__aspire_route0__TRANSFORMS__";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true);
        var annotations = gateway.Resource.Annotations;
        var initialCallbacks = annotations.OfType<EnvironmentCallbackAnnotation>().Count();
        var timeout = TimeSpan.FromSeconds(30);

        YarpRoute? sharedRoute = null;
        gateway.WithYarp(yarp => sharedRoute = yarp.AddRoute(SharedPath, DestinationPrefix + SharedPath));
        var route = Assert.IsType<YarpRoute>(sharedRoute);

        using var workerTimeout = new CancellationTokenSource(timeout);
        var cancellationToken = workerTimeout.Token;
        var barrier = new Barrier(WorkerCount);
        var workerIds = Enumerable.Range(0, WorkerCount).ToArray();
        Task[] workers = workerIds.Select(worker => Task.Factory.StartNew(() =>
            gateway.WithYarp(yarp =>
            {
                barrier.SignalAndWait(cancellationToken);
                var path = $"/route-{worker}";
                yarp.AddRoute(path, DestinationPrefix + path);
                route.WithTransform(transform =>
                {
                    barrier.SignalAndWait(cancellationToken);
                    transform["PathPrefix"] = $"/transform-{worker}";
                });
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var allWorkers = Task.WhenAll(workers);
        try
        {
            await allWorkers.WaitAsync(timeout + timeout);
        }
        finally
        {
            // Only dispose once no participant can still be using the barrier.
            if (allWorkers.IsCompleted)
            {
                barrier.Dispose();
            }
        }

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);
        Assert.Equal(initialCallbacks + 1, annotations.OfType<EnvironmentCallbackAnnotation>().Count());

        var routeIds = GetConfigurationIds(env.Keys, "ROUTES");
        var clusterIds = GetConfigurationIds(env.Keys, "CLUSTERS");
        var expectedIndices = Enumerable.Range(0, WorkerCount + 1);
        Assert.Equal(expectedIndices.Select(i => $"aspire_route{i}").Order(StringComparer.Ordinal), routeIds);
        Assert.Equal(expectedIndices.Select(i => $"aspire_destination_cluster{i}").Order(StringComparer.Ordinal), clusterIds);

        var routes = routeIds.Select(id => (
            Path: env[$"REVERSEPROXY__ROUTES__{id}__MATCH__PATH"],
            ClusterId: env[$"REVERSEPROXY__ROUTES__{id}__CLUSTERID"])).ToArray();
        Assert.Equal(workerIds.Select(i => $"/route-{i}").Append(SharedPath).Order(StringComparer.Ordinal),
            routes.Select(route => route.Path).Order(StringComparer.Ordinal));
        Assert.Equal(clusterIds, routes.Select(route => route.ClusterId).Order(StringComparer.Ordinal));
        foreach (var (path, clusterId) in routes)
        {
            Assert.Equal(DestinationPrefix + path, env[$"REVERSEPROXY__CLUSTERS__{clusterId}__DESTINATIONS__destination1__ADDRESS"]);
        }

        Assert.Equal(SharedPath, env["REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH"]);
        Assert.Equal(workerIds.Select(i => $"/transform-{i}").Order(StringComparer.Ordinal),
            env.Where(pair => pair.Key.StartsWith(TransformPrefix, StringComparison.Ordinal))
                .Select(pair => pair.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task VerifyProjectHostedYarpComposesEnvironmentInCallbackOrder()
    {
        const string PathKey = "REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH";
        const string OrderKey = "REVERSEPROXY__ROUTES__aspire_route0__ORDER";
        const string AddressKey = "REVERSEPROXY__CLUSTERS__aspire_cluster_backend__DESTINATIONS__destination1__ADDRESS";
        const string AppRouteKey = "REVERSEPROXY__ROUTES__appsettings__MATCH__PATH";
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var gateway = builder.AddDotnetProject("gateway", "Gateway.csproj", options => options.ExcludeLaunchProfile = true)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables[PathKey] = "/default";
                context.EnvironmentVariables.TryAdd(AppRouteKey, "/existing");
            });
        gateway.WithYarp(yarp =>
        {
            yarp.AddRoute("/generated", yarp.AddCluster("backend", "https://example.com/")).WithOrder(1);
            gateway.WithEnvironment(OrderKey, "2");
        }).WithEnvironment(AddressKey, "https://override.example.com/");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            gateway.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/generated", env[PathKey]);
        Assert.Equal("aspire_cluster_backend", env["REVERSEPROXY__ROUTES__aspire_route0__CLUSTERID"]);
        Assert.Equal("2", env[OrderKey]);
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
        Assert.Equal(Array.Empty<string>(), env.Keys.Where(key =>
            key.StartsWith("REVERSEPROXY__", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("YARP_DISABLE_SPA_FALLBACK", StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifySpaFallbackCanBeEnabledBeforeOrAfterStaticFiles(bool configureFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp");
        if (configureFirst)
        {
            yarp.WithSpaFallback();
        }

        yarp.WithStaticFiles();
        if (!configureFirst)
        {
            yarp.WithSpaFallback();
        }

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/{**path:nonfile}", env["REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__PATH"]);
        Assert.Equal("2147483647", env["REVERSEPROXY__ROUTES__aspireSpaFallback__ORDER"]);
        Assert.Equal("*", env["REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__HOSTS__0"]);
        Assert.Equal("http://127.0.0.1:{yarp.bindings.http.targetPort}", env["REVERSEPROXY__CLUSTERS__aspireSpaFallback__DESTINATIONS__self__ADDRESS"]);
        Assert.Equal("true", env["YARP_DISABLE_SPA_FALLBACK"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifySpaFallbackCanBeDisabledBeforeOrAfterStaticFiles(bool configureFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var yarp = builder.AddYarp("yarp");
        if (configureFirst)
        {
            yarp.WithSpaFallback(false);
        }

        yarp.WithStaticFiles();
        if (!configureFirst)
        {
            yarp.WithSpaFallback(false);
        }

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("true", env["YARP_ENABLE_STATIC_FILES"]);
        Assert.Equal("true", env["YARP_DISABLE_SPA_FALLBACK"]);
        Assert.Equal(Array.Empty<string>(), env.Keys.Where(key => key.StartsWith("REVERSEPROXY__", StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    [Fact]
    public async Task VerifySpaFallbackRequiresStaticFilesEvenWhenConfiguredFirst()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp").WithSpaFallback();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal(Array.Empty<string>(), env.Keys.Where(key => key.StartsWith("REVERSEPROXY__", StringComparison.OrdinalIgnoreCase)).ToArray());

        var yarpWithStaticFiles = builder.AddYarp("yarp-with-static-files").WithSpaFallback().WithStaticFiles();
        env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarpWithStaticFiles.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("/{**path:nonfile}", env["REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__PATH"]);
    }

    [Fact]
    public async Task VerifyRepeatedStaticFilesConfigureOnlyOneFallback()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var yarp = builder.AddYarp("yarp")
            .WithStaticFiles()
            .WithSpaFallback(false)
            .WithStaticFiles()
            .WithSpaFallback();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);
        var keys = env.Keys.Where(key => key.StartsWith("REVERSEPROXY__", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
        [
            "REVERSEPROXY__CLUSTERS__aspireSpaFallback__DESTINATIONS__self__ADDRESS",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__CLUSTERID",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__HOSTS__0",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__METHODS__0",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__METHODS__1",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__PATH",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__ORDER",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__TRANSFORMS__0__PATHSET",
            "REVERSEPROXY__ROUTES__aspireSpaFallback__TRANSFORMS__1__REQUESTHEADERORIGINALHOST",
        ], keys);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run, true)]
    [InlineData(DistributedApplicationOperation.Run, false)]
    [InlineData(DistributedApplicationOperation.Publish, true)]
    [InlineData(DistributedApplicationOperation.Publish, false)]
    public async Task VerifySpaFallbackAvoidsExistingRouteAndClusterNames(DistributedApplicationOperation operation, bool configureFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation);
        var testProvider = new TestServiceProvider();
        testProvider.AddService<IDeveloperCertificateService>(new TestDeveloperCertificateService(
            new List<X509Certificate2>(),
            supportsContainerTrust: false,
            trustCertificate: true,
            tlsTerminate: false));
        testProvider.AddService(new DistributedApplicationOptions());
        testProvider.AddService(Options.Create(new DcpOptions()));

        var yarp = builder.AddYarp("yarp");
        var callbackCount = 0;
        if (configureFirst)
        {
            ConfigureEnvironment();
        }

        yarp.WithStaticFiles().WithSpaFallback();
        if (!configureFirst)
        {
            ConfigureEnvironment();
        }

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, operation, testProvider);

        Assert.Equal("/existing", env["ReverseProxy__Routes__ASPIRESpaFallback__Match__Path"]);
        Assert.Equal("http://example.test", env["ReverseProxy__Clusters__aspireSpaFallback1__Destinations__existing__Address"]);
        Assert.Equal("aspireSpaFallback2", env["REVERSEPROXY__ROUTES__aspireSpaFallback2__CLUSTERID"]);
        Assert.Equal("/{**path:nonfile}", env["REVERSEPROXY__ROUTES__aspireSpaFallback2__MATCH__PATH"]);
        Assert.Equal(
            operation == DistributedApplicationOperation.Run ? "http://127.0.0.1:5000" : "http://127.0.0.1:{yarp.bindings.http.targetPort}",
            env["REVERSEPROXY__CLUSTERS__aspireSpaFallback2__DESTINATIONS__self__ADDRESS"]);
        Assert.Equal(1, callbackCount);

        void ConfigureEnvironment()
        {
            yarp.WithEnvironment("ReverseProxy__Routes__ASPIRESpaFallback__Match__Path", "/existing")
                .WithEnvironment(context =>
                {
                    callbackCount++;
                    context.EnvironmentVariables["ReverseProxy__Clusters__aspireSpaFallback1__Destinations__existing__Address"] = "http://example.test";
                });
        }
    }

    [Theory]
    [InlineData("ReverseProxy__Clusters__ASPIRESpaFallback__Destinations__external__Address")]
    [InlineData("ReverseProxy:Clusters:ASPIRESpaFallback:Destinations:external:Address")]
    [InlineData("ReverseProxy__Clusters:ASPIRESpaFallback__Destinations:external__Address")]
    public async Task VerifySpaFallbackDoesNotShareAClusterConfiguredAfterIt(string clusterKey)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp")
            .WithStaticFiles()
            .WithSpaFallback()
            .WithEnvironment(clusterKey, "http://example.test");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("http://example.test", env[clusterKey]);
        Assert.Equal("aspireSpaFallback1", env["REVERSEPROXY__ROUTES__aspireSpaFallback1__CLUSTERID"]);
        Assert.Equal("http://127.0.0.1:{yarp.bindings.http.targetPort}", env["REVERSEPROXY__CLUSTERS__aspireSpaFallback1__DESTINATIONS__self__ADDRESS"]);
        Assert.Equal(
            [clusterKey],
            env.Keys.Where(key => key.Replace("__", ":", StringComparison.Ordinal)
                .StartsWith("ReverseProxy:Clusters:aspireSpaFallback:", StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    [Fact]
    public async Task VerifyEnvironmentCanOverrideTheNativeFallbackFlagAfterSpaFallback()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var yarp = builder.AddYarp("yarp")
            .WithStaticFiles()
            .WithSpaFallback()
            .WithEnvironment("YARP_DISABLE_SPA_FALLBACK", "false");

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, TestServiceProvider.Instance);

        Assert.Equal("false", env["YARP_DISABLE_SPA_FALLBACK"]);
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

        var yarp = builder.AddYarp("yarp").WithStaticFiles().WithSpaFallback();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Publish, testProvider);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
        Assert.Equal("/{**path:nonfile}", env["REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__PATH"]);
        Assert.Equal("http://127.0.0.1:{yarp.bindings.http.targetPort}", env["REVERSEPROXY__CLUSTERS__aspireSpaFallback__DESTINATIONS__self__ADDRESS"]);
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

        var yarp = builder.AddYarp("yarp").WithStaticFiles(workspace.Path).WithSpaFallback();

        var env = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(yarp.Resource, DistributedApplicationOperation.Run, testProvider);

        var value = Assert.Contains("YARP_ENABLE_STATIC_FILES", env);
        Assert.Equal("true", value);
        Assert.Equal("/{**path:nonfile}", env["REVERSEPROXY__ROUTES__aspireSpaFallback__MATCH__PATH"]);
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

    private static string[] GetConfigurationIds(IEnumerable<string> keys, string section)
    {
        // For example, REVERSEPROXY__ROUTES__aspire_route0__MATCH__PATH.
        var prefix = $"REVERSEPROXY__{section}__";
        return keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key.Split("__")[2])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class TestServiceDiscoveryResource(string name) : IResourceWithServiceDiscovery
    {
        public string Name => name;

        public ResourceAnnotationCollection Annotations { get; } = new ResourceAnnotationCollection();
    }
}
