// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retain legacy ProjectResource Kubernetes projection alongside executable/V2 deployment coverage.
#pragma warning disable ASPIRECOMPUTE002 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIRECOMPUTE003
#pragma warning disable ASPIREPIPELINES003

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Kubernetes.Resources;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Tests;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Aspire.Hosting.Kubernetes.Tests;

public class KubernetesPublisherTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("tcp", false, EndpointProperty.BrowserOrigins)]
    [InlineData("tcp", true, EndpointProperty.BrowserOrigins)]
    [InlineData("http", false, EndpointProperty.BrowserOrigins)]
    [InlineData("tcp", false, EndpointProperty.PrimaryBrowserOrigin)]
    [InlineData("tcp", true, EndpointProperty.PrimaryBrowserOrigin)]
    [InlineData("http", false, EndpointProperty.PrimaryBrowserOrigin)]
    public void BrowserOriginsRejectInternalOrNonHttpEndpoints(string scheme, bool external, EndpointProperty property)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image")
            .WithEndpoint(name: "endpoint", scheme: scheme, targetPort: 8080, isExternal: external);
        builder.AddContainer("consumer", "image").WithEnvironment("ORIGINS", web.GetEndpoint("endpoint").Property(property));
        using var app = builder.Build();

        var error = Assert.Throws<AggregateException>(app.Run);

        Assert.EndsWith(
            "Kubernetes cannot provide browser origins for endpoint 'endpoint' on resource 'web' because it is not an external HTTP(S) endpoint. " +
            "Reference an external HTTP(S) endpoint or supply an explicit origin parameter.", error.GetBaseException().Message);
        Assert.Empty(environment.Resource.CapturedHelmValues);
    }

    [Theory]
    [RequiresTools(["helm"])]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserOriginsRenderAsYamlString(bool configured)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        environment.AddIngress("public").WithHostname("public.example").WithHostname("alias.example").WithPath("/", web.GetEndpoint("http"));
        var origin = web.GetEndpoint("HTTP", KnownNetworkIdentifiers.LocalhostNetwork).BrowserOrigins;
        var token = builder.AddParameter("token", "test-token", secret: true);
        var json = builder.AddParameter("json", "[\"quoted\"]", publishValueAsDefault: true);
        builder.AddContainer("consumer", "image")
            .WithEnvironment("ORIGINS", origin)
            .WithEnvironment("CONFIG", ReferenceExpression.Create($"origins={origin}"))
            .WithEnvironment("SECRET_CONFIG", ReferenceExpression.Create($"origins={origin};json={json};token={token}"))
            .WithEnvironment("JSON_CONFIG", json)
            .WithEnvironment("UNICODE_CONFIG", ReferenceExpression.Create($"\U0001F680{origin}"))
            .WithEnvironment("UNICODE_SECRET", ReferenceExpression.Create($"\U0001F680{token}"))
            .WithEnvironment("TOKEN", token)
            .WithEnvironment("MULTILINE", builder.AddParameter("multiline", "first \"quoted\" line\nsecond\\line", publishValueAsDefault: true))
            .WithEnvironment("PORT", web.GetEndpoint("HTTP").Property(EndpointProperty.Port));
        var expected = configured ? "https://override.example,https://alias.example" : "http://public.example,http://alias.example";
        if (configured)
        {
            builder.Configuration["Parameters:web-http-BrowserOrigins"] = expected;
        }
        using var app = builder.Build();
        app.Run();

        await HelmDeploymentEngine.ResolveAndWriteDeployValuesAsync(workspace.Path, environment.Resource, TestContext.Current.CancellationToken);
        var rendered = new System.Text.StringBuilder();
        var errors = new System.Text.StringBuilder();
        var overridePath = Path.Combine(workspace.Path, HelmDeploymentEngine.GetDeployValuesFileName("env"));
        var arguments = "template origin-test . --show-only templates/consumer/config.yaml --show-only templates/consumer/secrets.yaml";
        if (File.Exists(overridePath))
        {
            arguments += $" -f \"{overridePath}\"";
        }
        var exitCode = await new DefaultHelmRunner().RunAsync(arguments, workspace.Path,
            line => rendered.AppendLine(line), line => errors.AppendLine(line), TestContext.Current.CancellationToken);
        Assert.True(exitCode == 0, errors.ToString());
        var yaml = new YamlStream();
        yaml.Load(new StringReader(rendered.ToString()));
        Assert.Equal(2, yaml.Documents.Count);
        var resources = yaml.Documents
            .Select(document => Assert.IsType<YamlMappingNode>(document.RootNode))
            .ToDictionary(resource => Assert.IsType<YamlScalarNode>(resource.Children[new YamlScalarNode("kind")]).Value!);
        var map = resources["ConfigMap"];
        var data = Assert.IsType<YamlMappingNode>(map.Children[new YamlScalarNode("data")]);
        Assert.Equal(expected, Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("ORIGINS")]).Value);
        Assert.Equal($"origins={expected}", Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("CONFIG")]).Value);
        Assert.Equal("first \"quoted\" line\nsecond\\line", Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("MULTILINE")]).Value);
        Assert.Equal("8080", Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("PORT")]).Value);
        Assert.Equal($"\U0001F680{expected}", Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("UNICODE_CONFIG")]).Value);
        var stringData = Assert.IsType<YamlMappingNode>(resources["Secret"].Children[new YamlScalarNode("stringData")]);
        Assert.Equal("[\"quoted\"]", Assert.IsType<YamlScalarNode>(data.Children[new YamlScalarNode("JSON_CONFIG")]).Value);
        Assert.Equal($"origins={expected};json=[\"quoted\"];token=test-token", Assert.IsType<YamlScalarNode>(stringData.Children[new YamlScalarNode("SECRET_CONFIG")]).Value);
        Assert.Equal("test-token", Assert.IsType<YamlScalarNode>(stringData.Children[new YamlScalarNode("TOKEN")]).Value);
        Assert.Equal("\U0001F680test-token", Assert.IsType<YamlScalarNode>(stringData.Children[new YamlScalarNode("UNICODE_SECRET")]).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BrowserOriginDefaultsRequireInputForDeferredTlsHostnameScope(bool gateway)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var hostname = builder.AddParameter("tls-hostname", "web.example.com");
        if (gateway)
        {
            environment.AddGateway("public").WithGatewayClass("test").WithHostname(hostname)
                .WithTls("certificate").WithRoute("web.example.com", "/", web.GetEndpoint("http"));
        }
        else
        {
            environment.AddIngress("public").WithHostname(hostname)
                .WithTls("certificate").WithPath("web.example.com", "/", web.GetEndpoint("http"));
        }
        var consumer = builder.AddContainer("consumer", "image")
            .WithEnvironment("ORIGIN", web.GetEndpoint("http").BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        var target = Assert.IsType<KubernetesResource>(consumer.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        Assert.Null(target.EnvironmentVariables["ORIGIN"].ParameterSource!.Default);
    }

    [Theory]
    [InlineData(false, "web.example.com", true)]
    [InlineData(true, "web.example.com", true)]
    [InlineData(false, "a.web.example.com", false)]
    [InlineData(true, "a.web.example.com", true)]
    [InlineData(false, "example.com", false)]
    [InlineData(true, "example.com", false)]
    [InlineData(false, "web.otherexample.com", false)]
    [InlineData(true, "web.otherexample.com", false)]
    [InlineData(false, "WEB.EXAMPLE.COM", true)]
    [InlineData(true, "WEB.EXAMPLE.COM", true)]
    public async Task BrowserOriginDefaultsRespectWildcardTlsHostnameScope(bool gateway, string hostname, bool https)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var consumer = builder.AddContainer("consumer", "image").WithEnvironment("ORIGIN", web.GetEndpoint("http").BrowserOrigins);
        if (gateway)
        {
            environment.AddGateway("public").WithGatewayClass("test").WithHostname("*.example.com")
                .WithTls("certificate").WithRoute(hostname, "/", web.GetEndpoint("http"));
        }
        else
        {
            environment.AddIngress("public").WithHostname("*.example.com")
                .WithTls("certificate").WithPath(hostname, "/", web.GetEndpoint("http"));
        }
        using var app = builder.Build();
        app.Run();

        var target = Assert.IsType<KubernetesResource>(consumer.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        Assert.Equal($"{(https ? "https" : "http")}://{hostname.ToLowerInvariant()}", await target.EnvironmentVariables["ORIGIN"].ParameterSource!.GetValueAsync(default));
        if (gateway)
        {
            var route = builder.Resources.OfType<KubernetesGatewayResource>().Single();
            Assert.Equal("*.example.com", route.GeneratedGateway!.Spec.Listeners.Single(listener => listener.Protocol == "HTTPS").Hostname);
        }
        else
        {
            var route = builder.Resources.OfType<KubernetesIngressResource>().Single();
            Assert.Equal(["*.example.com"], Assert.Single(route.GeneratedIngress!.Spec.Tls).Hosts);
        }
    }

    [Fact]
    public async Task BrowserOriginInputsKeepDistinctEndpointIdentities()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var first = builder.AddContainer("a-b", "image").WithHttpEndpoint(name: "c", targetPort: 80)
            .WithExternalHttpEndpoints().WithComputeEnvironment(environment);
        var second = builder.AddContainer("a", "image").WithHttpEndpoint(name: "b-c", targetPort: 80)
            .WithExternalHttpEndpoints().WithComputeEnvironment(environment);
        environment.AddIngress("first-ingress").WithPath("first.example", "/", first.GetEndpoint("c"));
        environment.AddIngress("second-ingress").WithPath("second.example", "/", second.GetEndpoint("b-c"));
        var consumer = builder.AddContainer("consumer", "image").WithComputeEnvironment(environment)
            .WithEnvironment("FIRST", first.GetEndpoint("c").BrowserOrigins)
            .WithEnvironment("SECOND", second.GetEndpoint("b-c").BrowserOrigins)
            .WithEnvironment("REPEATED", first.GetEndpoint("c").BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        var target = Assert.IsType<KubernetesResource>(consumer.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        var firstInput = target.EnvironmentVariables["FIRST"].ParameterSource!;
        var secondInput = target.EnvironmentVariables["SECOND"].ParameterSource!;
        Assert.NotSame(firstInput, secondInput);
        Assert.NotEqual(firstInput.Name, secondInput.Name);
        Assert.Same(firstInput, target.EnvironmentVariables["REPEATED"].ParameterSource);
        Assert.Equal("http://first.example", await firstInput.GetValueAsync(default));
        Assert.Equal("http://second.example", await secondInput.GetValueAsync(default));
        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BrowserOriginDefaultsFollowConfiguredPublicRoutes(bool gateway, bool tls)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var endpoint = web.GetEndpoint("http");
        if (gateway)
        {
            var route = environment.AddGateway("public").WithGatewayClass("test")
                .WithHostname("public.example").WithHostname("alias.example").WithRoute("/app", endpoint);
            if (tls)
            {
                route.WithTls("certificate");
            }
        }
        else
        {
            var route = environment.AddIngress("public").WithIngressClass("test")
                .WithHostname("public.example").WithHostname("alias.example").WithPath("/app", endpoint);
            if (tls)
            {
                route.WithTls("certificate");
            }
        }
        builder.AddContainer("consumer", "image")
            .WithEnvironment("ORIGIN", endpoint.PrimaryBrowserOrigin)
            .WithEnvironment("ORIGINS", endpoint.BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        var scheme = tls ? "https" : "http";
        var consumer = Assert.IsType<KubernetesResource>(builder.Resources.Single(resource => resource.Name == "consumer").GetDeploymentTargetAnnotation()!.DeploymentTarget);
        Assert.Equal($"{scheme}://public.example,{scheme}://alias.example", await consumer.EnvironmentVariables["ORIGINS"].ParameterSource!.GetValueAsync(default));
        Assert.Equal($"{scheme}://public.example", await consumer.EnvironmentVariables["ORIGIN"].ParameterSource!.GetValueAsync(default));
        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml").UseParameters(gateway, tls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BrowserOriginDefaultsUseOnlyMatchingHostScopedRoutes(bool gateway, bool tls)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var other = builder.AddContainer("other", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        if (gateway)
        {
            var route = environment.AddGateway("public").WithGatewayClass("test").WithHostname("inherited.example")
                .WithRoute("web.example", "/", web.GetEndpoint("http"))
                .WithRoute("other.example", "/", other.GetEndpoint("http"))
                .WithRoute("web.example", "/duplicate", web.GetEndpoint("http"));
            if (tls)
            {
                route.WithTls("certificate");
            }
        }
        else
        {
            var route = environment.AddIngress("public").WithHostname("inherited.example")
                .WithPath("web.example", "/", web.GetEndpoint("http"))
                .WithPath("other.example", "/", other.GetEndpoint("http"))
                .WithPath("web.example", "/duplicate", web.GetEndpoint("http"));
            if (tls)
            {
                route.WithTls("certificate");
            }
        }
        var consumer = builder.AddContainer("consumer", "image").WithEnvironment("ORIGINS", web.GetEndpoint("http").BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        var target = Assert.IsType<KubernetesResource>(consumer.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        var parameter = target.EnvironmentVariables["ORIGINS"].ParameterSource!;
        Assert.Equal("http://web.example", await parameter.GetValueAsync(default));
    }

    [Fact]
    public async Task BrowserOriginDefaultsAllowConfiguredOverride()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        environment.AddIngress("public").WithHostname("public.example").WithPath("/", web.GetEndpoint("http"));
        builder.Configuration["Parameters:web-http-BrowserOrigins"] = "https://override.example";
        builder.Configuration["Parameters:web-http-PrimaryBrowserOrigin"] = "https://primary.example";
        builder.AddContainer("consumer", "image")
            .WithEnvironment("ORIGIN", web.GetEndpoint("http").PrimaryBrowserOrigin)
            .WithEnvironment("ORIGINS", web.GetEndpoint("http").BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*.example")]
    [InlineData("example/path")]
    [InlineData("user@example")]
    [InlineData("example?query")]
    [InlineData("example#fragment")]
    [InlineData("example:8080")]
    [InlineData("example:80")]
    [InlineData("example:443")]
    [InlineData("parameter")]
    public void BrowserOriginsWithoutConcretePublicHostRequireInput(string? hostname)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080).WithExternalHttpEndpoints();
        var ingress = environment.AddIngress("public").WithPath("/", web.GetEndpoint("http"));
        if (hostname == "parameter")
        {
            ingress.WithHostname(builder.AddParameter("hostname", "public.example"));
        }
        else if (hostname is not null)
        {
            ingress.WithHostname(hostname);
        }
        builder.AddContainer("consumer", "image")
            .WithEnvironment("ORIGIN", web.GetEndpoint("http").PrimaryBrowserOrigin)
            .WithEnvironment("ORIGINS", web.GetEndpoint("http").BrowserOrigins);
        using var app = builder.Build();

        app.Run();

        var parameter = Assert.Single(environment.Resource.CapturedHelmValues, value => value.Parameter.Name == "web-http-BrowserOrigins").Parameter;
        Assert.Null(parameter.Default);
        Assert.True(parameter.Required);
        var primaryParameter = Assert.Single(environment.Resource.CapturedHelmValues, value => value.Parameter.Name == "web-http-PrimaryBrowserOrigin").Parameter;
        Assert.Null(primaryParameter.Default);
        Assert.True(primaryParameter.Required);
    }

    [Fact]
    public async Task BrowserUrlProjectionUsesPublisherExpression()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.Services.AddSingleton<IDeploymentStateManager>(new InMemoryDeploymentStateManager());
        var environment = builder.AddKubernetesEnvironment("env");
        builder.Configuration["Parameters:frontend-http-BrowserOrigins"] = "https://public.example,https://alias.example";
        var frontend = builder.AddContainer("frontend", "nginx:alpine").WithHttpEndpoint(port: 8080, targetPort: 8080).WithExternalHttpEndpoints();
        var origin = frontend.GetEndpoint("http").BrowserOrigins;
        builder.AddContainer("backend", "nginx:alpine")
            .WithEnvironment("ORIGIN", origin)
            .WithEnvironment("ORIGINS", frontend.GetEndpoint("http").BrowserOrigins)
            .WithEnvironment("CONFIG", ReferenceExpression.Create($"origin={origin}"));
        using var app = builder.Build();

        app.Run();

        Assert.Empty(environment.Resource.CapturedHelmValueProviders);
        Assert.Single(environment.Resource.CapturedHelmValues.Select(value => value.Parameter).Distinct());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await HelmDeploymentEngine.ResolveAndWriteDeployValuesAsync(workspace.Path, environment.Resource, cts.Token);

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates/backend/config.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, HelmDeploymentEngine.GetDeployValuesFileName("env"))), "yaml");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishAsync_SupportsFileKeyRef(bool? optional)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "nginx:alpine")
            .PublishAsKubernetesService(resource =>
            {
                var pod = resource.Workload!.PodTemplate.Spec;
                pod.Volumes.Add(new VolumeV1 { Name = "generated-env", EmptyDir = new() });
                pod.InitContainers.Add(new ContainerV1
                {
                    Name = "prepare-env",
                    Image = "docker.io/library/busybox:1.37@sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e",
                    Command = { "sh", "-ec" },
                    Args = { "printf \"SOURCE_KEY='generated-value'\\nOTHER_KEY='other-value'\\n\" > /out/app.env" },
                    VolumeMounts = { new VolumeMountV1 { Name = "generated-env", MountPath = "/out" } }
                });
                pod.Containers[0].Env.Add(new EnvVarV1
                {
                    Name = "APP_VALUE",
                    ValueFrom = new EnvVarSourceV1
                    {
                        FileKeyRef = new FileKeySelectorV1
                        {
                            VolumeName = "generated-env",
                            Path = "app.env",
                            Key = "SOURCE_KEY",
                            Optional = optional
                        }
                    }
                });
            });

        using var app = builder.Build();
        app.Run();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates/myapp/deployment.yaml")), "yaml")
            .UseParameters(optional);
    }

    [Fact]
    public async Task PublishAsync_OnlySerializesConfiguredLifecycleHandler()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "nginx:alpine")
            .PublishAsKubernetesService(resource =>
            {
                resource.Workload!.PodTemplate.Spec.Containers[0].Lifecycle = new LifecycleV1
                {
                    PreStop = new LifecycleHandlerV1 { Sleep = new SleepActionV1 { Seconds = 5 } },
                    PostStart = new LifecycleHandlerV1 { Exec = new ExecActionV1 { Command = { "sh", "-c", "echo started" } } }
                };
            });

        using var app = builder.Build();
        app.Run();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates/myapp/deployment.yaml")), "yaml");
    }

    [Fact]
    public async Task PublishAsync_GeneratesValidHelmChart()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var param0 = builder.AddParameter("param0");
        var param1 = builder.AddParameter("param1", secret: true);
        var param2 = builder.AddParameter("param2", "default", publishValueAsDefault: true);
        var param3 = builder.AddResource(ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, "param3"));
        var cs = builder.AddConnectionString("cs", ReferenceExpression.Create($"Url={param0}, Secret={param1}"));

        // Add a container to the application
        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
            .WithHttpEndpoint(targetPort: 8080)
            .WithEnvironment("param0", param0)
            .WithEnvironment("param1", param1)
            .WithEnvironment("param2", param2)
            .WithEnvironment("param3", param3)
            .WithReference(cs)
            .WithVolume("logs", "/logs")
            .WithArgs("--cs", cs.Resource);

        builder.AddProject<TestProject>("project1", launchProfileName: null)
            .WithReference(api.GetEndpoint("http"));

        var app = builder.Build();

        app.Run();

        // Assert
        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/project1/deployment.yaml",
            "templates/project1/config.yaml",
            "templates/myapp/deployment.yaml",
            "templates/myapp/service.yaml",
            "templates/myapp/config.yaml",
            "templates/myapp/secrets.yaml",
            "templates/env-dashboard/config.yaml"
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ParameterArgsAreRenderedAsHelmValueExpressions()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/15789: NATS passes its
        // user name (a single-value ReferenceExpression) and password (a secret ParameterResource)
        // as top-level container args, which previously failed with "Command line args must be strings".
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var user = builder.AddParameter("user", "nats", publishValueAsDefault: true);
        var password = builder.AddParameter("password", secret: true);
        var logLevel = builder.AddParameter("loglevel");

        builder.AddContainer("myapp", "nats", "2.11")
            .WithArgs(context =>
            {
                context.Args.Add("--user");
                context.Args.Add(ReferenceExpression.Create($"{user.Resource}"));
                context.Args.Add("--pass");
                context.Args.Add(password.Resource);
                context.Args.Add("--log");
                context.Args.Add(logLevel.Resource);
                context.Args.Add(ReferenceExpression.Create($"literal-{"value"}"));
            });

        var app = builder.Build();
        app.Run();

        // Helm substitutes values without YAML escaping, so expression args are emitted as plain
        // `tpl ... | quote` scalars that Helm quotes after evaluation (values may contain quotes or backslashes).
        // The template is therefore not valid YAML until Helm renders it, so assert on the emitted lines.
        var deployment = await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "templates/myapp/deployment.yaml"));
        var argsIndex = Array.FindIndex(deployment, l => l.Trim() == "args:");
        Assert.True(argsIndex >= 0);
        var args = deployment
            .Skip(argsIndex + 1)
            .TakeWhile(l => l.TrimStart().StartsWith("- ", StringComparison.Ordinal))
            .Select(l => l.TrimStart()[2..])
            .ToArray();

        Assert.Equal(
            [
                "\"--user\"",
                """{{ tpl "{{ .Values.config.myapp.user }}" . | quote }}""",
                "\"--pass\"",
                """{{ tpl "{{ .Values.secrets.myapp.password }}" . | quote }}""",
                "\"--log\"",
                """{{ tpl "{{ .Values.config.myapp.loglevel }}" . | quote }}""",
                "\"literal-value\"",
            ],
            args);

        // The parameters referenced by args must have entries in values.yaml so the templates render.
        var values = new DeserializerBuilder().Build().Deserialize<Dictionary<object, object>>(
            await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")));
        var config = (Dictionary<object, object>)((Dictionary<object, object>)values["config"])["myapp"];
        var secrets = (Dictionary<object, object>)((Dictionary<object, object>)values["secrets"])["myapp"];

        Assert.Equal("nats", config["user"]);
        Assert.True(config.ContainsKey("loglevel"));
        Assert.True(secrets.ContainsKey("password"));

        // Args-only parameters must not leak into the generated ConfigMap or Secret as environment variables.
        Assert.False(File.Exists(Path.Combine(workspace.Path, "templates/myapp/config.yaml")));
        Assert.False(File.Exists(Path.Combine(workspace.Path, "templates/myapp/secrets.yaml")));
    }

    [Fact]
    public void PublishAsync_SingleUnsupportedProviderArgIsRejected()
    {
        // Wrapping an unsupported manifest provider in a single-value ReferenceExpression must not
        // turn it into its unresolved placeholder (for example "{test-value}") in the container args.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "nats", "2.11")
            .WithArgs(context => context.Args.Add(ReferenceExpression.Create($"{new TestValueProvider("resolved-value")}")));

        var app = builder.Build();

        var error = Assert.Throws<AggregateException>(app.Run);
        var exception = Assert.IsType<NotSupportedException>(error.InnerException?.InnerException);
        Assert.Equal("Command line argument 0 on resource 'myapp' must be a string, but was 'HelmValue'.", exception.Message);
    }

    [Fact]
    public async Task PublishAsync_CompositeArgsUseGoCompatibleStringLiterals()
    {
        // Go template string literals reject the UTF-16 surrogate escapes JSON emits for supplementary
        // characters, so those are written as raw UTF-8. Escaped backslashes must be left alone.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var name = builder.AddParameter("name");

        builder.AddContainer("myapp", "nats", "2.11")
            .WithArgs(context =>
            {
                context.Args.Add(ReferenceExpression.Create($"\U0001F600-{name.Resource}"));
                context.Args.Add(ReferenceExpression.Create($@"\uD83D\uDE00-{name.Resource}"));
            });

        var app = builder.Build();
        app.Run();

        var deployment = await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "templates/myapp/deployment.yaml"));
        var argsIndex = Array.FindIndex(deployment, l => l.Trim() == "args:");
        Assert.True(argsIndex >= 0);
        var args = deployment
            .Skip(argsIndex + 1)
            .TakeWhile(l => l.TrimStart().StartsWith("- ", StringComparison.Ordinal))
            .Select(l => l.TrimStart()[2..])
            .ToArray();

        Assert.Equal(
            [
                "{{ tpl \"\U0001F600-{{ .Values.config.myapp.name }}\" . | quote }}",
                """{{ tpl "\\uD83D\\uDE00-{{ .Values.config.myapp.name }}" . | quote }}""",
            ],
            args);
    }

    [Fact]
    public async Task PublishAppliesServiceCustomizations()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env")
            .WithProperties(e => e.DefaultImagePullPolicy = "Always");

        // Add a container to the application
        var container = builder.AddContainer("service", "nginx")
            .WithEnvironment("ORIGINAL_ENV", "value")
            .PublishAsKubernetesService(serviceResource =>
            {
                serviceResource.Workload!.PodTemplate.Spec.Containers[0].ImagePullPolicy = "Always";
                (serviceResource.Workload as Deployment)!.Spec.RevisionHistoryLimit = 5;
            });

        var app = builder.Build();

        app.Run();

        // Assert
        var deploymentPath = Path.Combine(workspace.Path, "templates/service/deployment.yaml");
        Assert.True(File.Exists(deploymentPath));

        var content = await File.ReadAllTextAsync(deploymentPath);

        await Verify(content, "yaml");
    }

    [Fact]
    public async Task PublishAsync_CustomWorkloadAndResourceType()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // Add a container to the application
        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
            .WithHttpEndpoint(targetPort: 8080)
            .PublishAsKubernetesService(serviceResource =>
            {
                serviceResource.Workload = new ArgoRollout
                {
                    Metadata = { Name = "myapp-rollout", Labels = serviceResource.Labels.ToDictionary() },
                    Spec = { Template = serviceResource.Workload!.PodTemplate, Selector = { MatchLabels = serviceResource.Labels.ToDictionary() } }
                };
                serviceResource.AdditionalResources.Add(new KedaScaledObject
                {
                    Metadata = { Name = "myapp-scaler" },
                    Spec = { ScaleTargetRef = { Kind = serviceResource.Workload.Kind!, Name = serviceResource.Workload.Metadata.Name }, MaxReplicaCount = 3 }
                });
            });

        builder.AddProject<TestProject>("project1", launchProfileName: null)
            .WithReference(api.GetEndpoint("http"));

        var app = builder.Build();

        app.Run();

        // Assert
        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/myapp/rollout.yaml",
            "templates/myapp/service.yaml",
            "templates/myapp/config.yaml",
            "templates/myapp/scaler.yaml"
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_HorizontalPodAutoscalerMetricOnlyContainsConfiguredSource()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "nginx:alpine")
            .PublishAsKubernetesService(serviceResource =>
            {
                var scaler = new HorizontalPodAutoscalerV2
                {
                    Metadata = { Name = "myapp-hpa" },
                    Spec =
                    {
                        ScaleTargetRef = { Kind = serviceResource.Workload!.Kind!, Name = serviceResource.Workload.Metadata.Name },
                        MinReplicas = 1,
                        MaxReplicas = 3
                    }
                };

                scaler.Spec.Metrics.Add(new MetricSpecV2
                {
                    Type = "Resource",
                    Resource = new()
                    {
                        Name = "cpu",
                        Target = { Type = "Utilization", AverageUtilization = 80 }
                    }
                });

                serviceResource.AdditionalResources.Add(scaler);
            });

        using var app = builder.Build();
        app.Run();

        var hpaFile = Assert.Single(
            Directory.GetFiles(Path.Combine(workspace.Path, "templates", "myapp"), "*.yaml"),
            f => File.ReadAllText(f).Contains("kind: \"HorizontalPodAutoscaler\"", StringComparison.Ordinal));

        var yaml = new YamlStream();
        yaml.Load(new StringReader(await File.ReadAllTextAsync(hpaFile)));

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var spec = (YamlMappingNode)root.Children[new YamlScalarNode("spec")];
        var metric = (YamlMappingNode)Assert.Single(((YamlSequenceNode)spec.Children[new YamlScalarNode("metrics")]).Children);

        // Kubernetes rejects a metric that populates any source other than the one named by 'type'.
        Assert.Equal(
            ["resource", "type"],
            metric.Children.Keys.Select(k => ((YamlScalarNode)k).Value!).Order(StringComparer.Ordinal));

        var resource = (YamlMappingNode)metric.Children[new YamlScalarNode("resource")];
        Assert.Equal("cpu", ((YamlScalarNode)resource.Children[new YamlScalarNode("name")]).Value);
        var target = (YamlMappingNode)resource.Children[new YamlScalarNode("target")];
        Assert.Equal("Utilization", ((YamlScalarNode)target.Children[new YamlScalarNode("type")]).Value);
        Assert.Equal("80", ((YamlScalarNode)target.Children[new YamlScalarNode("averageUtilization")]).Value);
    }

    [Fact]
    public async Task PublishAsync_HorizontalPodAutoscalerObjectReferencesMatchKubernetesSchema()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "nginx:alpine")
            .PublishAsKubernetesService(serviceResource =>
            {
                var scaler = new HorizontalPodAutoscalerV2
                {
                    Metadata = { Name = "myapp-hpa" },
                    Spec =
                    {
                        ScaleTargetRef =
                        {
                            ApiVersion = "apps/v1",
                            Kind = "Deployment",
                            Name = serviceResource.Workload!.Metadata.Name
                        },
                        MinReplicas = 1,
                        MaxReplicas = 3
                    }
                };

                scaler.Spec.Metrics.Add(new MetricSpecV2
                {
                    Type = "Object",
                    Object = new()
                    {
                        Metric = { Name = "requests-per-second" },
                        DescribedObject =
                        {
                            ApiVersion = "networking.k8s.io/v1",
                            Kind = "Ingress",
                            Name = "main-route"
                        },
                        Target = { Type = "Value", Value = "2k" }
                    }
                });

                serviceResource.AdditionalResources.Add(scaler);
            });

        using var app = builder.Build();
        app.Run();

        var hpaFile = Assert.Single(
            Directory.GetFiles(Path.Combine(workspace.Path, "templates", "myapp"), "*.yaml"),
            f => File.ReadAllText(f).Contains("kind: \"HorizontalPodAutoscaler\"", StringComparison.Ordinal));

        var yaml = new YamlStream();
        yaml.Load(new StringReader(await File.ReadAllTextAsync(hpaFile)));

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var spec = (YamlMappingNode)root.Children[new YamlScalarNode("spec")];
        var metric = (YamlMappingNode)Assert.Single(((YamlSequenceNode)spec.Children[new YamlScalarNode("metrics")]).Children);
        var objectSource = (YamlMappingNode)metric.Children[new YamlScalarNode("object")];

        // CrossVersionObjectReference only allows apiVersion, kind and name; strict validation rejects 'metadata'.
        AssertCrossVersionObjectReference(
            (YamlMappingNode)spec.Children[new YamlScalarNode("scaleTargetRef")], "apps/v1", "Deployment", "myapp-deployment");
        AssertCrossVersionObjectReference(
            (YamlMappingNode)objectSource.Children[new YamlScalarNode("describedObject")], "networking.k8s.io/v1", "Ingress", "main-route");

        static void AssertCrossVersionObjectReference(YamlMappingNode reference, string apiVersion, string kind, string name)
        {
            Assert.Equal(
                ["apiVersion", "kind", "name"],
                reference.Children.Keys.Select(k => ((YamlScalarNode)k).Value!).Order(StringComparer.Ordinal));
            Assert.Equal(apiVersion, ((YamlScalarNode)reference.Children[new YamlScalarNode("apiVersion")]).Value);
            Assert.Equal(kind, ((YamlScalarNode)reference.Children[new YamlScalarNode("kind")]).Value);
            Assert.Equal(name, ((YamlScalarNode)reference.Children[new YamlScalarNode("name")]).Value);
        }
    }

    [Fact]
    public async Task PublishAsync_CustomManifestResource()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .PublishAsKubernetesService(serviceResource =>
            {
                serviceResource.AddManifest("keda.sh/v1alpha1", "ScaledObject", "myapp-scaler", manifest =>
                {
                    manifest.WithNamespace("autoscaling")
                        .WithLabel("example.com/custom", "true")
                        .WithAnnotation("example.com/source", "polyglot")
                        .WithField("spec.scaleTargetRef.kind", "Deployment")
                        .WithField("spec.scaleTargetRef.name", "myapp")
                        .WithField("spec.minReplicaCount", 1)
                        .WithField("spec.maxReplicaCount", (double)3)
                        .WithField("data.enabled", true);
                });
            });

        var app = builder.Build();

        app.Run();

        var manifestPath = Path.Combine(workspace.Path, "templates/myapp/scaler.yaml");
        Assert.True(File.Exists(manifestPath), $"Manifest should exist at {manifestPath}");

        var content = await File.ReadAllTextAsync(manifestPath);

        Assert.Contains("apiVersion: keda.sh/v1alpha1", content);
        Assert.Contains("kind: ScaledObject", content);
        Assert.Contains("myapp-scaler", content);
        Assert.Contains("namespace: \"autoscaling\"", content);
        Assert.Contains("example.com/custom: \"true\"", content);
        Assert.Contains("app.kubernetes.io/name:", content);
        Assert.Contains("example.com/source: \"polyglot\"", content);
        Assert.Contains("scaleTargetRef:", content);
        Assert.Contains("kind: \"Deployment\"", content);
        Assert.Contains("name: \"myapp\"", content);
        Assert.Contains("minReplicaCount: 1", content);

        var yaml = new YamlStream();
        yaml.Load(new StringReader(content));
        var root = Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
        var spec = Assert.IsType<YamlMappingNode>(root.Children.Single(static entry => entry.Key is YamlScalarNode { Value: "spec" }).Value);
        var maxReplicaCount = Assert.IsType<YamlScalarNode>(spec.Children.Single(static entry => entry.Key is YamlScalarNode { Value: "maxReplicaCount" }).Value);
        Assert.Equal("3", maxReplicaCount.Value);
        Assert.DoesNotContain("maxReplicaCount: 3.0", content);
        Assert.Contains("enabled: true", content);
    }

    [Fact]
    public async Task PublishAsync_ResolvesEndpointsOfExcludedResourceWithBindMount()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);

        var dependency = builder.AddContainer("dependency", "nginx")
            .WithHttpEndpoint(targetPort: 8080)
            .WithBindMount("./data", "/data")
            .ExcludeFromManifest();
        var endpoint = dependency.GetEndpoint("http");
        builder.AddContainer("consumer", "busybox")
            .WithEnvironment("TARGET", endpoint)
            .WithEnvironment("TARGET_HOST", endpoint.Property(EndpointProperty.Host))
            .WithEnvironment("TARGET_PORT", endpoint.Property(EndpointProperty.Port))
            .WaitFor(dependency);

        using var app = builder.Build();
        app.Run();

        Assert.Empty(dependency.Resource.Annotations.OfType<DeploymentTargetAnnotation>());
        var template = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.Path, "templates")));
        Assert.Equal("consumer", Path.GetFileName(template));
        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml");
    }

    [Fact]
    public void PublishAsync_BindMountErrorIdentifiesResourceAndMount()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("cache", "redis")
            .WithBindMount("./cache-data", "/data");

        using var app = builder.Build();
        var ex = Assert.ThrowsAny<Exception>(app.Run);

        var message = ex.ToString();
        Assert.Contains("Resource 'cache' has bind mounts", message);
        Assert.Contains("cache-data", message);
        Assert.Contains("'/data'", message);
    }

    [Fact]
    public void PublishAsync_ReportsEveryUnsupportedSettingTogether()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("cache", "redis")
            .WithBindMount("./cache-data", "/data")
            .WithBindMount("./cache-conf", "/usr/local/etc/redis");

        builder.AddContainer("web", "nginx")
            .WithEnvironment(context => context.EnvironmentVariables["ALLOWED_HOSTS"] = new[] { "contoso.com", "fabrikam.com" })
            .WithArgs(context => context.Args.Add(new[] { "--verbose" }));

        using var app = builder.Build();
        var ex = Assert.ThrowsAny<Exception>(app.Run);

        var message = ex.ToString();
        Assert.Contains("Resource 'cache' has bind mounts", message);
        Assert.Contains("cache-data", message);
        Assert.Contains("cache-conf", message);
        Assert.Contains("Failed to process environment variable 'ALLOWED_HOSTS' on resource 'web': Unsupported value type: String[]", message);
        Assert.Contains("Failed to process command line argument 0 on resource 'web': Unsupported value type: String[]", message);
    }

    [Fact]
    public void PublishAsync_KeepsCollectedErrorsWhenCallbackThrows()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("web", "nginx")
            .WithBindMount("./web-data", "/data")
            .WithEnvironment(context =>
            {
                if (context.Resource is not null)
                {
                    throw new InvalidOperationException("environment callback failed");
                }
            })
            .WithArgs(context => context.Args.Add(new[] { "--verbose" }));

        using var app = builder.Build();
        var ex = Assert.ThrowsAny<Exception>(app.Run);

        var message = ex.ToString();
        Assert.Contains("Resource 'web' has bind mounts", message);
        Assert.Contains("environment callback failed", message);
        Assert.Contains("Failed to process command line argument 0 on resource 'web': Unsupported value type: String[]", message);
    }

    [Fact]
    public void PublishAsync_ReportsThrowingConnectionStringWithOtherEnvironmentErrors()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");

        var db = builder.AddResource(new ThrowingConnectionStringResource("db"));

        builder.AddContainer("web", "nginx")
            .WithEnvironment("DB", db)
            .WithEnvironment(context => context.EnvironmentVariables["ALLOWED_HOSTS"] = new[] { "contoso.com" });

        using var app = builder.Build();
        var ex = Assert.ThrowsAny<Exception>(app.Run);

        var message = ex.ToString();
        Assert.Contains("Failed to process environment variable 'DB' on resource 'web': connection string unavailable", message);
        Assert.Contains("Failed to process environment variable 'ALLOWED_HOSTS' on resource 'web': Unsupported value type: String[]", message);
    }

    [Fact]
    public async Task PrepareDeploymentTargets_ReportsReferencedResourceFailureOnce()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var consumer = builder.AddContainer("consumer", "nginx");
        var dependency = builder.AddContainer("dependency", "nginx")
            .WithHttpEndpoint(targetPort: 8080)
            .WithBindMount("./data", "/data");
        consumer.WithEnvironment("TARGET", dependency.GetEndpoint("http"))
            .WithEnvironment(context => context.EnvironmentVariables["INVALID"] = new[] { "invalid" });
        using var app = builder.Build();
        var steps = await PipelineStepTestHelpers.CreateStepsAsync(app.Services, environment.Resource);
        var prepare = Assert.Single(steps, step => step.Name == "prepare-deployment-targets-env");

        var error = await Assert.ThrowsAsync<AggregateException>(() => PipelineStepTestHelpers.RunStepAsync(app.Services, prepare));

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Contains(error.InnerExceptions, ex => ex.Message.Contains("Resource 'dependency' has bind mounts", StringComparison.Ordinal));
        Assert.Contains(error.InnerExceptions, ex => ex.Message.Contains("environment variable 'INVALID' on resource 'consumer'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrepareDeploymentTargets_RetryAfterReferencedResourceFailure()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var consumer = builder.AddContainer("consumer", "nginx");
        var dependency = builder.AddContainer("dependency", "nginx")
            .WithHttpEndpoint(targetPort: 8080)
            .WithBindMount("./data", "/data");
        consumer.WithEnvironment("TARGET", dependency.GetEndpoint("http"));
        using var app = builder.Build();
        var steps = await PipelineStepTestHelpers.CreateStepsAsync(app.Services, environment.Resource);
        var prepare = Assert.Single(steps, step => step.Name == "prepare-deployment-targets-env");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PipelineStepTestHelpers.RunStepAsync(app.Services, prepare));
        Assert.Contains("Resource 'dependency' has bind mounts", error.Message);
        Assert.Empty(consumer.Resource.Annotations.OfType<DeploymentTargetAnnotation>());
        Assert.Empty(dependency.Resource.Annotations.OfType<DeploymentTargetAnnotation>());

        dependency.Resource.Annotations.Remove(Assert.Single(dependency.Resource.Annotations.OfType<ContainerMountAnnotation>()));
        await PipelineStepTestHelpers.RunStepAsync(app.Services, prepare);

        var consumerTarget = Assert.IsType<KubernetesResource>(consumer.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        var dependencyTarget = Assert.IsType<KubernetesResource>(dependency.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        Assert.NotNull(consumerTarget.Workload);
        Assert.NotNull(dependencyTarget.Workload);
        Assert.True(consumerTarget.EnvironmentVariables.ContainsKey("TARGET"));
    }

    [Fact]
    public void PublishAsync_AdditionalResourceWithSameNameAsGeneratedResourceDoesNotOverwriteTemplate()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // Additional resources commonly share the name of the generated object they target
        // (e.g. a GKE ServiceExport must have the same name as its Service).
        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithHttpEndpoint(targetPort: 8080)
            .PublishAsKubernetesService(serviceResource =>
            {
                serviceResource.AddManifest("net.gke.io/v1", "ServiceExport", serviceResource.Service!.Metadata.Name);
            });

        var app = builder.Build();

        app.Run();

        var templatesFolder = Path.Combine(workspace.Path, "templates", "myapp");
        var templates = Directory.GetFiles(templatesFolder, "*.yaml")
            .ToDictionary(static path => Path.GetFileName(path), File.ReadAllText);

        var serviceTemplate = Assert.Contains("service.yaml", templates);
        Assert.Contains("kind: \"Service\"", serviceTemplate);

        var serviceExportTemplate = Assert.Single(templates, t => t.Value.Contains("kind: ServiceExport", StringComparison.Ordinal));
        Assert.NotEqual("service.yaml", serviceExportTemplate.Key);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(serviceExportTemplate.Value));
        var root = Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
        var metadata = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("metadata")]);
        Assert.Equal("myapp-service", Assert.IsType<YamlScalarNode>(metadata.Children[new YamlScalarNode("name")]).Value);
    }

    [Fact]
    public void KubernetesManifestResourceWithFieldThrowsWhenIntermediatePathIsScalar()
    {
        var manifest = new KubernetesManifestResource("example.com/v1", "Example", "example");
        manifest.WithField("spec", "scalar");

        var exception = Assert.Throws<ArgumentException>(() => manifest.WithField("spec.replicas", 3));

        Assert.Contains("Cannot set nested manifest field 'spec.replicas' because 'spec' already has a scalar value.", exception.Message);
    }

    [Theory]
    [MemberData(nameof(InvalidManifestFieldValues))]
    public void KubernetesManifestResourceWithFieldRejectsInvalidValues(object value)
    {
        var manifest = new KubernetesManifestResource("example.com/v1", "Example", "example");
        manifest.WithField("spec.replicas", 3);

        Assert.Throws<ArgumentException>(() => manifest.WithField("spec", value));

        var spec = Assert.IsType<Dictionary<string, object?>>(Assert.Single(manifest.Fields).Value);
        Assert.Equal(3, Assert.Single(spec).Value);
    }

    public static TheoryData<object> InvalidManifestFieldValues => new()
    {
        new object(),
        double.NaN,
        double.PositiveInfinity,
        new Dictionary<int, object> { [1] = "invalid-key" },
        new Dictionary<string, object> { ["$handle"] = "resource", ["$type"] = "Resource" },
        new Dictionary<string, object> { ["nested"] = new object[] { new Dictionary<string, object> { ["$handle"] = "resource", ["$type"] = "Resource" } } },
        new Dictionary<string, object> { ["nested"] = new object[] { new object() } },
        new object[] { new Dictionary<string, object> { ["nested"] = double.NegativeInfinity } }
    };

    [Fact]
    public async Task PublishAsync_HandlesSpecialResourceName()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env")
                   .WithHelm(helm => helm.WithChartName("my-chart"));

        var param0 = builder.AddParameter("param0");
        var param1 = builder.AddParameter("param1", secret: true);
        var cs = builder.AddConnectionString("api-cs", ReferenceExpression.Create($"Url={param0}, Secret={param1}"));
        var csPlain = builder.AddConnectionString("api-cs2", ReferenceExpression.Create($"host.local:80"));
        var manualAlias = builder.AddConnectionString("manual-db", ReferenceExpression.Create($"unused"));

        var param3 = builder.AddResource(ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, "param3"));
        builder.AddProject<TestProject>("SpeciaL-ApP", launchProfileName: null)
            .WithEnvironment("param3", param3)
            .WithReference(cs)
            .WithReference(csPlain)
            .WithEnvironment("ConnectionStrings__api-cs2", "override")
            .WithReferenceEnvironment(ReferenceEnvironmentInjectionFlags.ConnectionProperties)
            .WithReference(manualAlias)
            .WithEnvironment("ConnectionStrings__manual-db", "manual");

        var app = builder.Build();

        app.Run();

        // Assert
        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/SpeciaL-ApP/deployment.yaml",
            "templates/SpeciaL-ApP/config.yaml",
            "templates/SpeciaL-ApP/secrets.yaml"
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ResourceWithProbes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // Add a container to the application
        var api = builder
            .AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpProbe(ProbeType.Readiness, "/ready")
            .WithHttpProbe(ProbeType.Liveness, "/health");

        builder
            .AddProject<TestProject>("project1", launchProfileName: null)
            .WithHttpsEndpoint()
            .WithHttpProbe(ProbeType.Readiness, "/ready", initialDelaySeconds: 60)
            .WithHttpProbe(ProbeType.Liveness, "/health");

        var app = builder.Build();

        app.Run();

        // Assert
        var expectedFiles = new[]
        {
            "templates/env-dashboard/deployment.yaml",
            "templates/myapp/deployment.yaml",
            "templates/project1/deployment.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithDockerfileFactory_WritesDockerfileToOutputFolder()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var dockerfileContent = "FROM alpine:latest\nRUN echo 'Generated for kubernetes'";
        var container = builder.AddContainer("testcontainer", "testimage")
                               .WithDockerfileFactory(".", context => dockerfileContent);

        var app = builder.Build();
        app.Run();

        // Verify Dockerfile was written to resource-specific path
        var dockerfilePath = Path.Combine(workspace.Path, "testcontainer.Dockerfile");
        Assert.True(File.Exists(dockerfilePath), $"Dockerfile should exist at {dockerfilePath}");
        var actualContent = await File.ReadAllTextAsync(dockerfilePath);

        await Verify(actualContent);
    }

    [Fact]
    public async Task PublishAsync_SupportsProjectedSecretVolumes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .PublishAsKubernetesService(serviceResource =>
            {
                var podTemplate = serviceResource.Workload!.PodTemplate;
                podTemplate.Spec.Volumes.Add(new()
                {
                    Name = "projected-secrets",
                    Projected = new()
                    {
                        DefaultMode = 420,
                        Sources =
                        {
                            new()
                            {
                                Secret = new()
                                {
                                    Name = "first-secret",
                                    Items =
                                    {
                                        new()
                                        {
                                            Key = "username",
                                            Path = "first/username"
                                        }
                                    }
                                }
                            },
                            new()
                            {
                                Secret = new()
                                {
                                    Name = "second-secret",
                                    Optional = true,
                                    Items =
                                    {
                                        new()
                                        {
                                            Key = "password",
                                            Mode = 256,
                                            Path = "second/password"
                                        }
                                    }
                                }
                            }
                        }
                    }
                });

                podTemplate.Spec.Containers[0].VolumeMounts.Add(new()
                {
                    Name = "projected-secrets",
                    MountPath = "/mnt/secrets",
                    ReadOnly = true
                });
            });

        var app = builder.Build();

        app.Run();

        var deploymentPath = Path.Combine(workspace.Path, "templates/myapp/deployment.yaml");
        var deployment = await File.ReadAllTextAsync(deploymentPath);

        await Verify(deployment, "yaml");
    }

    [Fact]
    public async Task PublishAsync_SupportsCsiVolumes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .PublishAsKubernetesService(serviceResource =>
            {
                var podTemplate = serviceResource.Workload!.PodTemplate;
                podTemplate.Spec.Volumes.Add(new()
                {
                    Name = "secrets-store",
                    Csi = new()
                    {
                        Driver = "secrets-store.csi.k8s.io",
                        ReadOnly = true,
                        FsType = "ext4",
                        VolumeAttributes =
                        {
                            ["secretProviderClass"] = "my-spc"
                        },
                        NodePublishSecretRef = new()
                        {
                            Name = "secrets-store-creds"
                        }
                    }
                });

                podTemplate.Spec.Containers[0].VolumeMounts.Add(new()
                {
                    Name = "secrets-store",
                    MountPath = "/mnt/secrets-store",
                    ReadOnly = true
                });
            });

        var app = builder.Build();

        app.Run();

        var deploymentPath = Path.Combine(workspace.Path, "templates/myapp/deployment.yaml");
        var deployment = await File.ReadAllTextAsync(deploymentPath);

        await Verify(deployment, "yaml");
    }

    [Fact]
    public async Task PublishAsync_OmitsCsiVolumeSourceWhenUnset()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .PublishAsKubernetesService(serviceResource =>
            {
                var podTemplate = serviceResource.Workload!.PodTemplate;
                podTemplate.Spec.Volumes.Add(new()
                {
                    Name = "scratch",
                    EmptyDir = new()
                });

                podTemplate.Spec.Containers[0].VolumeMounts.Add(new()
                {
                    Name = "scratch",
                    MountPath = "/mnt/scratch"
                });
            });

        var app = builder.Build();

        app.Run();

        var deploymentPath = Path.Combine(workspace.Path, "templates/myapp/deployment.yaml");
        var deployment = await File.ReadAllTextAsync(deploymentPath);

        await Verify(deployment, "yaml");
    }

    [Fact]
    public async Task PublishAsync_SupportsProjectedConfigMapDownwardApiAndServiceAccountTokenVolumes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .PublishAsKubernetesService(serviceResource =>
            {
                var podTemplate = serviceResource.Workload!.PodTemplate;
                podTemplate.Spec.Volumes.Add(new()
                {
                    Name = "projected-config",
                    Projected = new()
                    {
                        Sources =
                        {
                            new()
                            {
                                ConfigMap = new()
                                {
                                    Name = "app-config",
                                    Optional = true,
                                    Items =
                                    {
                                        new()
                                        {
                                            Key = "appsettings.json",
                                            Path = "config/appsettings.json"
                                        }
                                    }
                                }
                            },
                            new()
                            {
                                DownwardApi = new()
                                {
                                    Items =
                                    {
                                        new()
                                        {
                                            Path = "pod/name",
                                            FieldRef = new()
                                            {
                                                FieldPath = "metadata.name"
                                            }
                                        },
                                        new()
                                        {
                                            Mode = 256,
                                            Path = "resources/cpu-limit",
                                            ResourceFieldRef = new()
                                            {
                                                ContainerName = "myapp",
                                                Resource = "limits.cpu"
                                            }
                                        }
                                    }
                                }
                            },
                            new()
                            {
                                ServiceAccountToken = new()
                                {
                                    Audience = "api",
                                    ExpirationSeconds = 3600,
                                    Path = "tokens/api-token"
                                }
                            }
                        }
                    }
                });

                podTemplate.Spec.Containers[0].VolumeMounts.Add(new()
                {
                    Name = "projected-config",
                    MountPath = "/mnt/config",
                    ReadOnly = true
                });
            });

        var app = builder.Build();

        app.Run();

        var deploymentPath = Path.Combine(workspace.Path, "templates/myapp/deployment.yaml");
        var deployment = await File.ReadAllTextAsync(deploymentPath);

        await Verify(deployment, "yaml");
    }

    private sealed class ThrowingConnectionStringResource(string name) : Resource(name), IResourceWithConnectionString
    {
        public ReferenceExpression ConnectionStringExpression => throw new InvalidOperationException("connection string unavailable");
    }

    private sealed class KedaScaledObject() : BaseKubernetesResource("keda.sh/v1alpha1", "ScaledObject")
    {
        [YamlMember(Alias = "spec")]
        public KedaScaledObjectSpec Spec { get; set; } = new();

        public sealed class KedaScaledObjectSpec
        {
            [YamlMember(Alias = "scaleTargetRef")]
            public ScaleTargetRefSpec ScaleTargetRef { get; set; } = new();

            [YamlMember(Alias = "minReplicaCount")]
            public int MinReplicaCount { get; set; } = 1;

            [YamlMember(Alias = "maxReplicaCount")]
            public int MaxReplicaCount { get; set; } = 1;

            public sealed class ScaleTargetRefSpec
            {
                [YamlMember(Alias = "name")]
                public string Name { get; set; } = null!;
                [YamlMember(Alias = "kind")]
                public string Kind { get; set; } = "Deployment";
            }

            // Omitted other properties for brevity
        }
    }

    private sealed class ArgoRollout() : Workload("argoproj.io/v1alpha1", "Rollout")
    {
        public ArgoRolloutSpec Spec { get; set; } = new();

        public sealed class ArgoRolloutSpec
        {
            [YamlMember(Alias = "replicas")]
            public int Replicas { get; set; } = 1;

            [YamlMember(Alias = "template")]
            public PodTemplateSpecV1 Template { get; set; } = new();

            [YamlMember(Alias = "selector")]
            public LabelSelectorV1 Selector { get; set; } = new();

            // Omitted other properties for brevity
        }

        [YamlIgnore]
        public override PodTemplateSpecV1 PodTemplate => Spec.Template;
    }

    [Fact]
    public async Task KubernetesWithProjectResources()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // Add a project with multiple endpoint combinations
        var project = builder.AddProject<TestProjectWithLaunchSettings>("project1")
            .WithHttpEndpoint(name: "custom1") // port = null, targetPort = null
            .WithHttpEndpoint(port: 7001, name: "custom2") // port = 7001, targetPort = null
            .WithHttpEndpoint(targetPort: 7002, name: "custom3") // port = null, targetPort = 7002
            .WithHttpEndpoint(port: 7003, targetPort: 7004, name: "custom4"); // port = 7003, targetPort = 7004

        builder.AddContainer("api", "reg:api")
               .WithReference(project);

        var app = builder.Build();

        app.Run();

        // Assert
        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/project1/deployment.yaml",
            "templates/project1/service.yaml",
            "templates/project1/config.yaml",
            "templates/api/deployment.yaml",
            "templates/api/config.yaml"
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PublishUsesConfiguredContainerRegistry(bool explicitRegistry, bool customizeImage)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var registry = builder.AddContainerRegistry("registry", "default.example.com", "default");
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var project = builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();

        if (explicitRegistry)
        {
            var assignedRegistry = builder.AddContainerRegistry("assigned-registry", "registry.example.com", "apps");
            environment.WithContainerRegistry(registry);
            project.WithContainerRegistry(registry).WithContainerRegistry(assignedRegistry);
        }

        var callbackCount = 0;
        if (customizeImage)
        {
            project.WithImagePushOptions(context =>
            {
                callbackCount++;
                context.Options.RemoteImageName = "services/backend";
                context.Options.RemoteImageTag = "v2";
            });
        }

        using var app = builder.Build();

        await app.RunAsync();

        Assert.Equal(customizeImage ? 1 : 0, callbackCount);
        Assert.Same(project.Resource, Assert.Single(environment.Resource.CapturedHelmImageReferences).Resource);

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", "api", "deployment.yaml")), "yaml")
            .UseParameters(explicitRegistry, customizeImage);
    }

    [Fact]
    public async Task PublishUsesContainerRegistryParameterDefaults()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var endpoint = builder.AddParameter("registry-endpoint", "registry.example.com", publishValueAsDefault: true);
        var repository = builder.AddParameter("registry-repository", "apps", publishValueAsDefault: true);
        var registry = builder.AddContainerRegistry("registry", endpoint, repository);
        builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithContainerRegistry(registry);
        using var app = builder.Build();

        await app.RunAsync();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PublishDefersContainerRegistryParameters(bool repositoryParameter, bool secret)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var endpoint = builder.AddParameter("registry-endpoint", "registry.example.com", publishValueAsDefault: true);
        var repository = builder.AddParameter("registry-repository", "apps", publishValueAsDefault: true);
        var deferredValue = repositoryParameter ? "apps" : "registry.example.com";
        var deferred = builder.AddParameter("deferred", deferredValue, secret: secret);
        var registry = builder.AddContainerRegistry("registry",
            repositoryParameter ? endpoint : deferred,
            repositoryParameter ? deferred : repository);
        var project = builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithContainerRegistry(registry);
        using var app = builder.Build();

        await app.RunAsync();

        Assert.Same(project.Resource, Assert.Single(environment.Resource.CapturedHelmImageReferences).Resource);
        var publishedValues = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml"));
        await HelmDeploymentEngine.ResolveAndWriteDeployValuesAsync(workspace.Path, environment.Resource, CancellationToken.None);

        await Verify(publishedValues, "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, HelmDeploymentEngine.GetDeployValuesFileName("env"))), "yaml")
            .UseParameters(repositoryParameter, secret);
    }

    [Fact]
    public async Task PublishDefersSecretContainerRegistryDefaults()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var endpoint = builder.AddResource(ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, "registry-endpoint"));
        var registry = builder.AddContainerRegistry("registry", endpoint);
        builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithContainerRegistry(registry);
        using var app = builder.Build();

        await app.RunAsync();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishDefersMissingContainerRegistryParameters(bool repositoryParameter)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var endpoint = builder.AddParameter("registry-endpoint", "registry.example.com", publishValueAsDefault: true);
        var missing = builder.AddParameter("missing");
        var registry = builder.AddContainerRegistry("registry",
            repositoryParameter ? endpoint : missing,
            repositoryParameter ? missing : null);
        builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithContainerRegistry(registry)
            .WithImagePushOptions(_ => throw new InvalidOperationException("Deferred image must not be resolved during publish."));
        using var app = builder.Build();

        await app.RunAsync();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .UseParameters(repositoryParameter);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishDefersContainerRegistryOutputs(bool repositoryOutput)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var output = ReferenceExpression.Create($"{new TestValueProvider("provisioned-value")}");
        var registry = builder.AddResource(new ContainerRegistryResource("registry",
            repositoryOutput ? ReferenceExpression.Create($"registry.example.com") : output,
            repositoryOutput ? output : null));
        var project = builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithContainerRegistry(registry)
            .WithImagePushOptions(_ => throw new InvalidOperationException("Deferred image must not be resolved during publish."));
        using var app = builder.Build();

        await app.RunAsync();

        Assert.Same(project.Resource, Assert.Single(environment.Resource.CapturedHelmImageReferences).Resource);
        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .UseParameters(repositoryOutput);
    }

    [Fact]
    public async Task PublishUsesContainerRegistryForDockerfileWithoutChangingPrebuiltImages()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var registry = builder.AddContainerRegistry("registry", "registry.example.com");
        builder.AddExecutable("worker", "node", ".")
            .PublishAsDockerFile()
            .WithContainerRegistry(registry);
        builder.AddContainer("cache", "redis", "7")
            .WithContainerRegistry(registry);
        using var app = builder.Build();

        await app.RunAsync();

        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", "worker", "deployment.yaml")), "yaml")
            .AppendContentAsFile(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", "cache", "deployment.yaml")), "yaml");
    }

    [Fact]
    public async Task KubernetesWithDotnetProjectUsesImageParameterAndProjectEndpoint()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");
        builder.AddDotnetProject("api", "api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        using var app = builder.Build();

        app.Run();

        await Verify(File.ReadAllText(Path.Combine(workspace.Path, "Chart.yaml")), "yaml")
            .AppendContentAsFile(File.ReadAllText(Path.Combine(workspace.Path, "values.yaml")), "yaml")
            .AppendContentAsFile(File.ReadAllText(Path.Combine(workspace.Path, "templates", "api", "deployment.yaml")), "yaml")
            .AppendContentAsFile(File.ReadAllText(Path.Combine(workspace.Path, "templates", "api", "service.yaml")), "yaml")
            .AppendContentAsFile(File.ReadAllText(Path.Combine(workspace.Path, "templates", "api", "config.yaml")), "yaml");
    }

    [Fact]
    public async Task KubernetesMapsPortsForBaitAndSwitchResources()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");
        var api = builder.AddExecutable("api", "node", ".")
            .PublishAsDockerFile()
            .WithHttpEndpoint(env: "PORT");
        builder.AddContainer("gateway", "nginx")
            .WithHttpEndpoint(targetPort: 8080)
            .WithReference(api.GetEndpoint("http"));
        var app = builder.Build();
        app.Run();
        // Assert
        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/api/deployment.yaml",
            "templates/api/service.yaml",
            "templates/api/config.yaml",
            "templates/gateway/deployment.yaml",
            "templates/gateway/config.yaml"
        };
        SettingsTask settingsTask = default!;
        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];
            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }
        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ProjectAndExecutableVolumesUseDefaultStorageAndEnvironmentPaths()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        builder.AddProject<TestProject>("project", launchProfileName: null)
            .WithVolume("project-data", "/srv/project", env: "DATA_PATH");
        builder.AddExecutable("executable", "node", ".")
            .PublishAsDockerFile()
            .WithVolume("executable-data", "/srv/executable", env: "DATA_PATH");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/project/config.yaml",
            "templates/project/deployment.yaml",
            "templates/executable/config.yaml",
            "templates/executable/deployment.yaml",
            "values.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task KubernetesTreatsZeroPublicPortAsUnspecified()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env");
        builder.AddContainer("database", "image")
            .WithEndpoint(name: "tcp", port: 0, targetPort: 1433);

        var app = builder.Build();
        app.Run();

        var servicePath = Path.Combine(workspace.Path, "templates/database/service.yaml");
        await Verify(File.ReadAllText(servicePath), "yaml");
    }

    [Fact]
    public async Task KubernetesEndpointReferenceUsesServicePortNotTargetPort()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/18321
        // When an endpoint has a distinct exposed `port` and container `targetPort`, a reference to
        // that endpoint must resolve to the Kubernetes Service `port` (what clients connect to), not
        // the container `targetPort`. The generated Service maps port -> targetPort, so a URL using
        // the targetPort points at a port the Service is not listening on.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("k8s");

        var questdb = builder.AddContainer("questdb", "questdb/questdb:9.4.1")
            .WithHttpEndpoint(port: 9002, targetPort: 9000, name: "http");

        builder.AddContainer("web", "questdb/questdb:9.4.1")
            .WithEnvironment("QDB_CLIENT_CONF", questdb.GetEndpoint("http"));

        var app = builder.Build();
        app.Run();

        // Assert. values.yaml holds the resolved reference URL (must use service port 9002), while
        // questdb/service.yaml shows the Service mapping port 9002 -> targetPort 9000.
        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/questdb/service.yaml",
            "templates/web/config.yaml"
        };
        SettingsTask settingsTask = default!;
        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];
            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }
        await settingsTask;
    }

    [Fact]
    public async Task KubernetesIngressAndGatewayRouteToServicePortForDistinctPorts()
    {
        // Companion to KubernetesEndpointReferenceUsesServicePortNotTargetPort (issue #18321).
        // The GetEndpoint fix only touches service-to-service reference resolution; Ingress and
        // Gateway backends resolve ports on separate code paths. This test locks in that all three
        // stay consistent for an endpoint with a distinct exposed `port` (9002) and container
        // `targetPort` (9000):
        //   - service.yaml maps Service port 9002 -> targetPort 9000
        //   - the Ingress backend references the Service port by NAME ("http"), so it is decoupled
        //     from the numeric port and resolves through the Service to 9002 -> 9000
        //   - the Gateway HTTPRoute backendRef uses the numeric Service port 9002 (not 9000)
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var k8s = builder.AddKubernetesEnvironment("k8s");

        var ingress = k8s.AddIngress("ingress").WithIngressClass("nginx");
        var gateway = k8s.AddGateway("gateway").WithGatewayClass("nginx");

        var api = builder.AddContainer("api", "questdb/questdb:9.4.1")
            .WithHttpEndpoint(port: 9002, targetPort: 9000, name: "http")
            .WithExternalHttpEndpoints();

        ingress.WithPath("/api", api.GetEndpoint("http"));
        gateway.WithRoute("/api", api.GetEndpoint("http"));

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/api/service.yaml",
            "templates/ingress/ingress.yaml",
            "templates/gateway/route.yaml"
        };
        SettingsTask settingsTask = default!;
        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];
            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }
        await settingsTask;
    }

    [Fact]
    public async Task KubernetesProbeUsesContainerTargetPortNotServicePort()
    {
        // Guards EndpointProperty.TargetPort => GetPort(targetPort) in KubernetesResource.GetEndpointValue.
        // Probes run against the pod directly (not through the Service), so when an endpoint has a
        // distinct exposed `port` (9002) and container `targetPort` (9000), the generated probe must
        // target the container port 9000. This is the inverse of issue #18321: client-facing
        // references use the Service port, but the probe must keep using the container target port.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("k8s");

        builder.AddContainer("api", "questdb/questdb:9.4.1")
            .WithHttpEndpoint(port: 9002, targetPort: 9000, name: "http")
            .WithHttpProbe(ProbeType.Readiness, "/ready");

        var app = builder.Build();
        app.Run();

        // deployment.yaml carries the probe (httpGet.port must be 9000, the container port), while
        // service.yaml shows the Service mapping port 9002 -> targetPort 9000.
        var expectedFiles = new[]
        {
            "templates/api/deployment.yaml",
            "templates/api/service.yaml"
        };
        SettingsTask settingsTask = default!;
        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];
            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }
        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_EmbeddedParametersInEnvironmentExpressionsPopulateValues()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // Regression for https://github.com/microsoft/aspire/issues/11140: the base chart keeps
        // deployment parameters empty, but every nested Helm reference must still be declared.
        var host = builder.AddParameter("host", "localhost");
        var token = builder.AddParameter("token", "test-token", secret: true);

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment("SOME_URL", $"http://{host}/test")
            .WithEnvironment("SECRET_URL", $"http://{host}/test?token={token}");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/myapp/config.yaml",
            "templates/myapp/secrets.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ConflictingEmbeddedParameterValuesPathReportsError()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);

        builder.AddKubernetesEnvironment("env");

        var host = builder.AddParameter("host", "parameter-host", publishValueAsDefault: true);

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment("host", "environment-host")
            .WithEnvironment("URL", $"http://{host}/test");

        using var app = builder.Build();
        await app.RunAsync();

        Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Contains(
            "Resource 'myapp' maps both environment value 'host' and embedded parameter 'host' " +
            "to Helm values path 'config.myapp.host'. Rename one of them so each value has a unique Helm path.",
            Assert.IsType<string>(reporter.CompletionMessage));
    }

    [Fact]
    public async Task PublishAsync_EmbeddedParametersWithSameNormalizedValuesPathReportError()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);

        builder.AddKubernetesEnvironment("env");

        var dashedHost = builder.AddParameter("api-host", "dashed-host", publishValueAsDefault: true);
        var underscoredHost = new ParameterResource("api_host", _ => "underscored-host");

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment("URL", $"http://{dashedHost}/{underscoredHost}");

        using var app = builder.Build();
        await app.RunAsync();

        Assert.Equal(CompletionState.CompletedWithError, reporter.ResultCompletionState);
        Assert.Contains(
            "Resource 'myapp' maps both embedded parameter 'api-host' and embedded parameter 'api_host' " +
            "to Helm values path 'config.myapp.api_host'. Rename one of them so each value has a unique Helm path.",
            Assert.IsType<string>(reporter.CompletionMessage));
    }

    [Fact]
    public async Task PublishAsync_DistinctEmbeddedParameterSourcesWithSameNameReportError()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var firstHost = new ParameterResource("host", _ => "first-host");
        var secondHost = new ParameterResource("host", _ => "second-host");

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment("URL", $"http://{firstHost}/{secondHost}");

        using var app = builder.Build();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync());

        Assert.Contains(
            "Resource 'myapp' maps multiple distinct embedded parameter sources named 'host' " +
            "to Helm values path 'config.myapp.host'. Reuse the same ParameterResource instance " +
            "or give each source a unique name.",
            exception.ToString());
    }

    [Fact]
    public async Task PublishAsync_DistinctConditionalParameterSourcesWithSameNameReportError()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var firstCondition = new ParameterResource("enable-tls", _ => bool.TrueString);
        var secondCondition = new ParameterResource("enable-tls", _ => bool.FalseString);

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["FIRST"] = ReferenceExpression.CreateConditional(
                    firstCondition,
                    bool.TrueString,
                    ReferenceExpression.Create($"enabled"),
                    ReferenceExpression.Create($"disabled"));
                context.EnvironmentVariables["SECOND"] = ReferenceExpression.CreateConditional(
                    secondCondition,
                    bool.TrueString,
                    ReferenceExpression.Create($"enabled"),
                    ReferenceExpression.Create($"disabled"));
            });

        using var app = builder.Build();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync());

        Assert.Contains(
            "Resource 'myapp' maps multiple distinct condition parameter sources named 'enable-tls' " +
            "to Helm values path 'parameters.myapp.enable_tls'. Reuse the same ParameterResource instance " +
            "or give each source a unique name.",
            exception.ToString());
    }

    [Fact]
    public async Task PublishAsync_CompositeExpressionPreservesExpressionShape()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var first = builder.AddParameter("first", "alpha", publishValueAsDefault: true);
        var second = builder.AddParameter("second", "beta", publishValueAsDefault: true);

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment("COMPOSITE", $"prefix-{{literal}}-{second}-{first}-{second}-suffix");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/myapp/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_SharedEmbeddedParameterIsScopedPerResource()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var sharedHost = builder.AddParameter("shared-host", "shared.internal", publishValueAsDefault: true);

        builder.AddContainer("first", "nginx")
            .WithEnvironment("URL", $"http://{sharedHost}/first");

        builder.AddContainer("second", "nginx")
            .WithEnvironment("URL", $"http://{sharedHost}/second");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/first/config.yaml",
            "templates/second/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_HandlesConditionalReferenceExpression()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment(context =>
            {
                var conditional = ReferenceExpression.CreateConditional(
                    new TestValueProvider(bool.TrueString),
                    bool.TrueString,
                    ReferenceExpression.Create($",ssl=true"),
                    ReferenceExpression.Empty);

                context.EnvironmentVariables["TLS_SUFFIX"] = conditional;

                var conditionalFalse = ReferenceExpression.CreateConditional(
                    new TestValueProvider(bool.FalseString),
                    bool.TrueString,
                    ReferenceExpression.Create($",ssl=true"),
                    ReferenceExpression.Create($",ssl=false"));

                context.EnvironmentVariables["TLS_SUFFIX_FALSE"] = conditionalFalse;
            });

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/myapp/deployment.yaml",
            "templates/myapp/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ConditionalBranchesCaptureEmbeddedParameters()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var mode = ParameterResourceBuilderExtensions.CreateParameter(builder.Configuration, "2mode", secret: false, defaultValue: "enabled");
        mode.Annotations.Add(new NameValidationPolicyAnnotation { ValidateStartsWithLetter = false });
        builder.AddResource(mode);

        var user = builder.AddParameter("user", "alice", publishValueAsDefault: true);
        var password = new ParameterResource("2fa", _ => "test-password", secret: true);
        password.Annotations.Add(new NameValidationPolicyAnnotation { ValidateStartsWithLetter = false });
        builder.AddResource(password);

        builder.AddContainer("myapp", "nginx")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["OPTIONS"] = ReferenceExpression.CreateConditional(
                    mode,
                    "enabled",
                    ReferenceExpression.Create($"user={user};password={password}"),
                    ReferenceExpression.Create($"user={user};disabled"));
            });

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/myapp/secrets.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_HandlesConditionalReferenceExpressionWithParameterCondition()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var environment = builder.AddKubernetesEnvironment("env");

        // Use a real ParameterResource as the condition with a known default value.
        var enableTls = builder.AddParameter("enable-tls", "True", publishValueAsDefault: true);

        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment(context =>
            {
                var conditional = ReferenceExpression.CreateConditional(
                    enableTls.Resource,
                    bool.TrueString,
                    ReferenceExpression.Create($",ssl=true"),
                    ReferenceExpression.Create($",ssl=false"));

                context.EnvironmentVariables["TLS_SUFFIX"] = conditional;
            });

        var app = builder.Build();
        app.Run();

        Assert.Contains(environment.Resource.CapturedHelmValues, captured =>
            captured.Section == "parameters" &&
            captured.ResourceKey == "myapp" &&
            captured.ValueKey == "enable_tls" &&
            captured.Parameter == enableTls.Resource);

        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/myapp/deployment.yaml",
            "templates/myapp/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_ResolvesEndpointTlsEnabledProperty()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var cache = builder.AddContainer("cache", "redis")
            .WithEndpoint(targetPort: 6379, name: "tcp", scheme: "tcp")
            .WithEndpoint(targetPort: 6380, name: "tls", scheme: "tcp")
            .WithEndpoint("tls", endpoint => endpoint.TlsEnabled = true);

        builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment("CACHE_TLS", cache.GetEndpoint("tls").Property(EndpointProperty.TlsEnabled))
            .WithEnvironment("CACHE_PLAIN_TLS", cache.GetEndpoint("tcp").Property(EndpointProperty.TlsEnabled));

        var app = builder.Build();
        app.Run();

        var valuesContent = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml"));

        Assert.Contains("CACHE_TLS: \"True\"", valuesContent);
        Assert.Contains("CACHE_PLAIN_TLS: \"False\"", valuesContent);
    }

    [Fact]
    public async Task PublishAsync_ConditionalWithParameterBranch_UsesIfElseSyntax()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        // The condition is a ParameterResource, and one branch also references a parameter.
        // This uses {{ if eq ... }}...{{ else }}...{{ end }} syntax since ternary arguments
        // can't contain nested Helm expressions.
        var enableTls = builder.AddParameter("enable-tls", "True", publishValueAsDefault: true);
        var tlsSuffix = builder.AddParameter("tls-suffix", ",ssl=true", publishValueAsDefault: true);

        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment(context =>
            {
                var conditional = ReferenceExpression.CreateConditional(
                    enableTls.Resource,
                    bool.TrueString,
                    ReferenceExpression.Create($"{tlsSuffix.Resource}"),
                    ReferenceExpression.Create($",ssl=false"));

                context.EnvironmentVariables["TLS_SUFFIX"] = conditional;
            });

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/env-dashboard/deployment.yaml",
            "templates/env-dashboard/service.yaml",
            "templates/myapp/deployment.yaml",
            "templates/myapp/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_NonIdentifierEnvironmentVariableKeysUseHelmIndex()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        builder.AddContainer("web", "nginx")
            .WithEnvironment("Logging__LogLevel__Microsoft.AspNetCore", "Warning")
            .WithEnvironment("Logging__LogLevel__Microsoft_AspNetCore", "Information")
            .WithEnvironment("1.feature", "enabled")
            .WithEnvironment("2FA_ENABLED", "enabled")
            .WithEnvironment("01", "numeric-looking");

        using var app = builder.Build();
        await app.RunAsync();

        var expectedFiles = new[]
        {
            "values.yaml",
            "templates/web/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    [RequiresTools(["helm"])]
    public async Task PublishAsync_PreservesHelmScalarConfigKeys()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.AddKubernetesEnvironment("env").WithDashboard(false);
        builder.AddContainer("web", "nginx")
            .WithEnvironment("01", "numeric-looking")
            .WithEnvironment("08", "octal-looking")
            .WithEnvironment("1e3", "exponent-looking")
            .WithEnvironment("2026-12-08", "date-looking");

        using var app = builder.Build();
        await app.RunAsync();

        var valuesYaml = new YamlStream();
        using (var reader = new StringReader(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "values.yaml"))))
        {
            valuesYaml.Load(reader);
        }

        var valuesRoot = Assert.IsType<YamlMappingNode>(valuesYaml.Documents.Single().RootNode);
        var configValues = Assert.IsType<YamlMappingNode>(valuesRoot["config"]["web"]);
        AssertKeysAreDoubleQuoted(configValues, "01", "08", "1e3");

        var rendered = new System.Text.StringBuilder();
        var errors = new System.Text.StringBuilder();
        var exitCode = await new DefaultHelmRunner().RunAsync(
            "template scalar-config-test . --show-only templates/web/config.yaml",
            workspace.Path,
            line => rendered.AppendLine(line),
            line => errors.AppendLine(line),
            TestContext.Current.CancellationToken);

        Assert.True(exitCode == 0, errors.ToString());
        var manifestYaml = new YamlStream();
        manifestYaml.Load(new StringReader(rendered.ToString()));

        var manifestRoot = Assert.IsType<YamlMappingNode>(manifestYaml.Documents.Single().RootNode);
        var configMapData = Assert.IsType<YamlMappingNode>(manifestRoot["data"]);
        AssertKeysAreDoubleQuoted(configMapData, "01", "08", "1e3", "2026-12-08");
        Assert.Equal("numeric-looking", Assert.IsType<YamlScalarNode>(configMapData["01"]).Value);
        Assert.Equal("octal-looking", Assert.IsType<YamlScalarNode>(configMapData["08"]).Value);
        Assert.Equal("exponent-looking", Assert.IsType<YamlScalarNode>(configMapData["1e3"]).Value);
        Assert.Equal("date-looking", Assert.IsType<YamlScalarNode>(configMapData["2026-12-08"]).Value);

        static void AssertKeysAreDoubleQuoted(YamlMappingNode mapping, params string[] keys)
        {
            foreach (var key in keys)
            {
                var scalarKey = Assert.IsType<YamlScalarNode>(
                    mapping.Children.Keys.Single(node => node is YamlScalarNode scalar && scalar.Value == key));
                Assert.Equal(YamlDotNet.Core.ScalarStyle.DoubleQuoted, scalarKey.Style);
            }
        }
    }

    [Fact]
    [RequiresTools(["helm"])]
    public async Task PublishAsync_NonIdentifierParameterNameRendersInManifestScalar()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var storageClass = ParameterResourceBuilderExtensions.CreateParameter(
            builder.Configuration,
            "2class",
            secret: false,
            defaultValue: null);
        storageClass.Annotations.Add(new NameValidationPolicyAnnotation { ValidateStartsWithLetter = false });
        var storageClassBuilder = builder.AddResource(storageClass);
        builder.Configuration["Parameters:2class"] = "managed-csi";

        var environment = builder.AddKubernetesEnvironment("env").WithDashboard(false);
        var volume = environment.AddPersistentVolume("data").WithStorageClass(storageClassBuilder);
        builder.AddContainer("service", "nginx")
            .WithEnvironment("08", "octal-looking")
            .WithEnvironment("1e3", "exponent-looking")
            .WithEnvironment("2026-12-08", "date-looking")
            .WithVolume("data", "/data")
            .WithPersistentVolume(volume);

        using var app = builder.Build();
        await app.RunAsync();
        await HelmDeploymentEngine.ResolveAndWriteDeployValuesAsync(
            workspace.Path, environment.Resource, TestContext.Current.CancellationToken);

        var rendered = new System.Text.StringBuilder();
        var errors = new System.Text.StringBuilder();
        var overridePath = Path.Combine(workspace.Path, HelmDeploymentEngine.GetDeployValuesFileName("env"));
        var arguments = $"template storageclass-test . --show-only templates/data/data.yaml --show-only templates/service/config.yaml -f \"{overridePath}\"";
        var exitCode = await new DefaultHelmRunner().RunAsync(
            arguments,
            workspace.Path,
            line => rendered.AppendLine(line),
            line => errors.AppendLine(line),
            TestContext.Current.CancellationToken);

        Assert.True(exitCode == 0, errors.ToString());
        var yaml = new YamlStream();
        yaml.Load(new StringReader(rendered.ToString()));
        var manifests = yaml.Documents
            .Select(document => Assert.IsType<YamlMappingNode>(document.RootNode))
            .ToArray();
        var persistentVolumeClaim = manifests.Single(manifest =>
            Assert.IsType<YamlScalarNode>(manifest["kind"]).Value == "PersistentVolumeClaim");
        var spec = Assert.IsType<YamlMappingNode>(persistentVolumeClaim["spec"]);
        Assert.Equal("managed-csi", Assert.IsType<YamlScalarNode>(spec["storageClassName"]).Value);

        var configMap = manifests.Single(manifest =>
            Assert.IsType<YamlScalarNode>(manifest["kind"]).Value == "ConfigMap");
        var data = Assert.IsType<YamlMappingNode>(configMap["data"]);
        Assert.Equal("octal-looking", Assert.IsType<YamlScalarNode>(data["08"]).Value);
        Assert.Equal("exponent-looking", Assert.IsType<YamlScalarNode>(data["1e3"]).Value);
        Assert.Equal("date-looking", Assert.IsType<YamlScalarNode>(data["2026-12-08"]).Value);
    }

    [Fact]
    public async Task PublishAsync_HandlesScalarEnvironmentVariableTypes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env");

        var api = builder.AddContainer("myapp", "mcr.microsoft.com/dotnet/aspnet:8.0")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["BOOL_TRUE"] = true;
                context.EnvironmentVariables["BOOL_FALSE"] = false;
                context.EnvironmentVariables["INT_VALUE"] = 42;
                context.EnvironmentVariables["DOUBLE_VALUE"] = 3.14;
                context.EnvironmentVariables["DATETIMEOFFSET_VALUE"] = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
                context.EnvironmentVariables["TIMESPAN_VALUE"] = TimeSpan.FromMinutes(90);
                context.EnvironmentVariables["URI_VALUE"] = new Uri("https://example.com/path");
                int? nullableIntWithValue = 7;
                context.EnvironmentVariables["NULLABLE_INT_WITH_VALUE"] = nullableIntWithValue!;
            })
            .WithEnvironment("STRING_VALUE", "hello");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "Chart.yaml",
            "values.yaml",
            "templates/myapp/deployment.yaml",
            "templates/myapp/config.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            var fileExtension = Path.GetExtension(filePath)[1..];

            if (settingsTask is null)
            {
                settingsTask = Verify(File.ReadAllText(filePath), fileExtension);
            }
            else
            {
                settingsTask = settingsTask.AppendContentAsFile(File.ReadAllText(filePath), fileExtension);
            }
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithPvcStorageType_GeneratesValidPersistentVolumeClaim()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/16504 (PVC emits empty
        // dataSource/dataSourceRef/selector blocks) caused by eager `= new()` initialization of
        // complex sub-properties on V1 spec types; once those properties are nullable the YAML
        // serializer's OmitNull configuration suppresses the empty mappings.
        //
        // Also asserts that the publisher does NOT emit a bare PersistentVolume manifest for
        // DefaultStorageType = "pvc": dynamic provisioning is driven by the storageClassName on
        // the PVC, and a PV without a PersistentVolumeSource (csi/hostPath/local/nfs/...) is
        // rejected by `kubectl apply`. See
        // https://kubernetes.io/docs/concepts/storage/persistent-volumes/#dynamic.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env")
            .WithProperties(env =>
            {
                env.DefaultStorageType = "pvc";
                env.DefaultStorageClassName = "managed-csi";
                env.DefaultStorageSize = "10Gi";
                env.DefaultStorageReadWritePolicy = "ReadWriteOnce";
            });

        builder.AddContainer("service", "nginx")
            .WithVolume("data", "/var/lib/data");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/service/deployment.yaml",
            "templates/service/data-pvc.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);

            // Empty `{ }` mappings on the specific spec fields that Kubernetes rejects are
            // the failure mode the bug fixes address; assert against them explicitly so a
            // regression is obvious without snapshot-diffing. Uses the targeted helper
            // because valid Kubernetes YAML routinely contains `{}` shorthand (e.g.
            // `emptyDir: {}`, `resources: {}`), which a bare Assert.DoesNotContain("{}")
            // would flag as a false positive.
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        // The bare PV manifest (data-pv.yaml) must NOT be emitted — see method comment.
        var legacyPv = Path.Combine(workspace.Path, "templates", "service", "data-pv.yaml");
        Assert.False(File.Exists(legacyPv), "DefaultStorageType=\"pvc\" must not emit a bare PV; dynamic provisioning is driven by the PVC's storageClassName.");

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithHostPathStorageType_EmitsHostPathVolumeOnPodSpec()
    {
        // Regression test for the hostPath emission path in WithPodSpecVolumes. When
        // DefaultStorageType = "hostpath" the publisher renders the volume directly as a
        // pod hostPath volume (no PV/PVC objects are emitted — only the Deployment manifest
        // is produced). The original bug emitted empty `{}` mappings on the hostPath
        // sub-properties; with the nullable-property fixes those are now suppressed.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.AddKubernetesEnvironment("env")
            .WithProperties(env =>
            {
                env.DefaultStorageType = "hostpath";
                env.DefaultStorageSize = "5Gi";
            });

        builder.AddContainer("service", "nginx")
            .WithVolume("logs", "/var/log/service");

        var app = builder.Build();
        app.Run();

        var deploymentPath = Path.Combine(workspace.Path, "templates", "service", "deployment.yaml");
        Assert.True(File.Exists(deploymentPath));

        var deploymentContent = await File.ReadAllTextAsync(deploymentPath);
        Assert.DoesNotContain("{}", deploymentContent);

        await Verify(deploymentContent, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_BindsByName_PromotesToStatefulSet()
    {
        // First-class persistent volumes bind to a workload by matching a
        // ContainerMountAnnotation source name. The publisher routes the pod's
        // volumes[] entry through the generated PVC and promotes the workload to a
        // StatefulSet (regardless of whether the resource implements
        // IResourceWithConnectionString).
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");

        var data = k8s.AddPersistentVolume("data")
            .WithStorageClass("managed-csi")
            .WithCapacity("20Gi")
            .WithAccessMode(PersistentVolumeAccessMode.ReadWriteOnce)
            .WithVolumeAnnotation("volume.beta.kubernetes.io/storage-provisioner", "disk.csi.azure.com");

        builder.AddContainer("service", "nginx")
            .WithVolume("data", "/var/lib/data")
            .WithPersistentVolume(data);

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/service/statefulset.yaml",
            "templates/data/data.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        // The pre-existing per-resource PVC under templates/service/ must NOT be emitted —
        // the binding consumes the volume mount and routes it to the standalone PVC instead.
        var legacyPvc = Path.Combine(workspace.Path, "templates", "service", "data-pvc.yaml");
        Assert.False(File.Exists(legacyPvc), "Bound volumes must not also be emitted via the env-default PV/PVC path.");

        // And no Deployment manifest for the bound workload — it must promote to StatefulSet.
        var deploymentPath = Path.Combine(workspace.Path, "templates", "service", "deployment.yaml");
        Assert.False(File.Exists(deploymentPath), "Workloads bound to a persistent volume must render as a StatefulSet, not a Deployment.");

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_OnProject_BindsViaMountPathOverload()
    {
        // Closes https://github.com/microsoft/aspire/issues/9430 — projects can bind a
        // persistent volume via the (volume, mountPath) overload, which adds the
        // ContainerMountAnnotation itself.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");

        var media = k8s.AddPersistentVolume("media")
            .WithStorageClass("azurefile-csi")
            .WithCapacity("100Gi")
            .WithAccessMode(PersistentVolumeAccessMode.ReadWriteMany);

        builder.AddProject<TestProject>("api", launchProfileName: null)
            .WithPersistentVolume(media, "/srv/media");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/api/statefulset.yaml",
            "templates/media/media.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_WithConfigurationAppliesToGeneratedClaim()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");
        var data = k8s.AddPersistentVolume("data")
            .WithPersistentVolumeName("existing-volume")
            .WithConfiguration(claim =>
            {
                claim.Metadata.Labels["example.com/retention"] = "retain";
                claim.Spec.VolumeMode = "Filesystem";
            });

        builder.AddContainer("service", "nginx")
            .WithPersistentVolume(data, "/var/lib/data");

        var app = builder.Build();
        app.Run();

        Assert.NotNull(data.Resource.GeneratedClaim);
        var claim = data.Resource.GeneratedClaim!;
        Assert.Equal("retain", claim.Metadata.Labels["example.com/retention"]);
        Assert.Equal("Filesystem", claim.Spec.VolumeMode);

        var claimPath = Path.Combine(workspace.Path, "templates", "data", "data.yaml");
        Assert.True(File.Exists(claimPath));
        var content = await File.ReadAllTextAsync(claimPath);
        await Verify(content, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_StorageClassConfigurationPreservesOmissionAndEmptyValue()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env")
            .WithProperties(environment => environment.DefaultStorageClassName = "default-class");
        var omitted = k8s.AddPersistentVolume("omitted")
            .WithPersistentVolumeName("existing-volume")
            .WithoutStorageClass();
        var empty = k8s.AddPersistentVolume("empty")
            .WithStorageClass(string.Empty);

        builder.AddContainer("service", "nginx")
            .WithPersistentVolume(omitted, "/var/lib/data")
            .WithPersistentVolume(empty, "/var/lib/empty");

        var app = builder.Build();
        app.Run();

        var omittedClaimPath = Path.Combine(workspace.Path, "templates", "omitted", "omitted.yaml");
        var emptyClaimPath = Path.Combine(workspace.Path, "templates", "empty", "empty.yaml");
        Assert.True(File.Exists(omittedClaimPath));
        Assert.True(File.Exists(emptyClaimPath));

        var omittedClaim = await File.ReadAllTextAsync(omittedClaimPath);
        var emptyClaim = await File.ReadAllTextAsync(emptyClaimPath);

        await Verify(omittedClaim, "yaml")
            .AppendContentAsFile(emptyClaim, "yaml");
    }

    [Fact]
    public async Task PublishAsync_PersistentVolumeStorageClassLastCallWins()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var k8s = builder.AddKubernetesEnvironment("env")
            .WithProperties(environment => environment.DefaultStorageClassName = "default-class");
        var parameter = builder.AddParameter("storageclass");
        var volumes = new[]
        {
            k8s.AddPersistentVolume("explicit").WithoutStorageClass().WithStorageClass("fast"),
            k8s.AddPersistentVolume("classless").WithoutStorageClass().WithStorageClass(""),
            k8s.AddPersistentVolume("parameter").WithoutStorageClass().WithStorageClass(parameter),
            k8s.AddPersistentVolume("omitted").WithStorageClass("fast").WithoutStorageClass(),
            k8s.AddPersistentVolume("omitted-parameter").WithStorageClass(parameter).WithoutStorageClass(),
        };

        foreach (var volume in volumes)
        {
            builder.AddContainer($"{volume.Resource.Name}-service", "nginx")
                .WithPersistentVolume(volume, "/data");
        }

        using var app = builder.Build();
        app.Run();

        SettingsTask settingsTask = default!;
        foreach (var volume in volumes)
        {
            var name = volume.Resource.Name;
            var content = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", name, $"{name}.yaml"));
            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_PersistentVolumeStorageClassPreservesEmptyParameter()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var k8s = builder.AddKubernetesEnvironment("env")
            .WithProperties(environment => environment.DefaultStorageClassName = "");
        var empty = builder.AddParameter("empty-class", "", publishValueAsDefault: true);
        var whitespace = builder.AddParameter("whitespace-class", " \t", publishValueAsDefault: true);
        var volumes = new[]
        {
            k8s.AddPersistentVolume("default"),
            k8s.AddPersistentVolume("classless").WithStorageClass(empty),
            k8s.AddPersistentVolume("whitespace").WithStorageClass(whitespace),
        };

        foreach (var volume in volumes)
        {
            builder.AddContainer($"{volume.Resource.Name}-service", "nginx")
                .WithPersistentVolume(volume, "/data");
        }

        using var app = builder.Build();
        app.Run();

        SettingsTask settingsTask = default!;
        foreach (var volume in volumes)
        {
            var name = volume.Resource.Name;
            var content = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", name, $"{name}.yaml"));
            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_PersistentVolumeCallbacksRunInOrderAfterDefaults()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        var k8s = builder.AddKubernetesEnvironment("env");
        var volume = k8s.AddPersistentVolume("data")
            .WithStorageClass("fast")
            .WithPersistentVolumeName("original-volume")
            .WithConfiguration(claim =>
            {
                Assert.Equal("fast", claim.Spec.StorageClassName);
                Assert.Equal("original-volume", claim.Spec.VolumeName);
                claim.Spec.StorageClassName = "";
                claim.Spec.VolumeName = "replacement-volume";
                claim.Metadata.Labels["stage"] = "first";
            })
            .WithConfiguration(claim =>
            {
                Assert.Equal("first", claim.Metadata.Labels["stage"]);
                claim.Metadata.Labels["stage"] = "second";
            });
        builder.AddContainer("service", "nginx").WithPersistentVolume(volume, "/data");

        using var app = builder.Build();
        app.Run();

        var content = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "templates", "data", "data.yaml"));
        await Verify(content, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_KubernetesCustomizationOverridesDefaultFsGroup()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");
        var data = k8s.AddPersistentVolume("data");

        builder.AddProject<TestProject>("api", launchProfileName: null)
            .WithPersistentVolume(data, "/srv/data")
            .PublishAsKubernetesService(resource =>
            {
                var podSpec = resource.Workload?.PodTemplate.Spec
                    ?? throw new InvalidOperationException("The Kubernetes workload was not generated.");
                podSpec.SecurityContext ??= new();
                podSpec.SecurityContext.FsGroup = 3000;
            });

        var app = builder.Build();
        app.Run();

        var statefulSetPath = Path.Combine(workspace.Path, "templates", "api", "statefulset.yaml");
        var content = await File.ReadAllTextAsync(statefulSetPath);

        await Verify(content, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_KubernetesCustomizationCanRemoveDefaultSecurityContext()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");
        var data = k8s.AddPersistentVolume("data");

        builder.AddProject<TestProject>("api", launchProfileName: null)
            .WithPersistentVolume(data, "/srv/data")
            .PublishAsKubernetesService(resource =>
            {
                var podSpec = resource.Workload?.PodTemplate.Spec
                    ?? throw new InvalidOperationException("The Kubernetes workload was not generated.");
                podSpec.SecurityContext = null;
            });

        var app = builder.Build();
        app.Run();

        var statefulSetPath = Path.Combine(workspace.Path, "templates", "api", "statefulset.yaml");
        var content = await File.ReadAllTextAsync(statefulSetPath);

        var yaml = new YamlStream();
        using (var reader = new StringReader(content))
        {
            yaml.Load(reader);
        }

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var podSpec = (YamlMappingNode)root["spec"]["template"]["spec"];
        Assert.False(podSpec.Children.ContainsKey(new YamlScalarNode("securityContext")));

        await Verify(content, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_EnvironmentUsesDeploymentMountPath()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var kubernetes = builder.AddKubernetesEnvironment("env");
        var volume = kubernetes.AddPersistentVolume("media")
            .WithStorageClass("azurefile-csi")
            .WithCapacity("100Gi")
            .WithAccessMode(PersistentVolumeAccessMode.ReadWriteMany);

        builder.AddProject<TestProject>("api", launchProfileName: null)
            .WithPersistentVolume(volume, "/srv/media", env: "MEDIA_PATH");

        var app = builder.Build();
        var store = app.Services.GetRequiredService<IAspireStore>();
        var localPath = KubernetesPersistentVolumeLocalStorage.GetPath(store, volume.Resource);

        app.Run();

        Assert.False(Directory.Exists(localPath));

        var expectedFiles = new[]
        {
            "templates/api/config.yaml",
            "templates/api/statefulset.yaml",
            "templates/media/media.yaml",
            "values.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_StorageClassConfigurationControlsGeneratedClaim()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env")
            .WithProperties(environment => environment.DefaultStorageClassName = "default-class");

        var defaultVolume = k8s.AddPersistentVolume("default");
        var explicitVolume = k8s.AddPersistentVolume("explicit")
            .WithStorageClass("explicit-class");
        var omittedVolume = k8s.AddPersistentVolume("omitted")
            .WithoutStorageClass();

        builder.AddContainer("default-service", "nginx")
            .WithPersistentVolume(defaultVolume, "/data");
        builder.AddContainer("explicit-service", "nginx")
            .WithPersistentVolume(explicitVolume, "/data");
        builder.AddContainer("omitted-service", "nginx")
            .WithPersistentVolume(omittedVolume, "/data");

        var app = builder.Build();
        app.Run();

        Assert.Equal("default-class", ReadStorageClassName(workspace.Path, "default"));
        Assert.Equal("explicit-class", ReadStorageClassName(workspace.Path, "explicit"));
        Assert.Null(ReadStorageClassName(workspace.Path, "omitted"));
    }

    [Fact]
    public async Task PublishAsync_WithPersistentVolumeEnvironment_OnContainerAndExecutable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var kubernetes = builder.AddKubernetesEnvironment("env");
        var containerVolume = kubernetes.AddPersistentVolume("container-data")
            .WithCapacity("1Gi");
        var executableVolume = kubernetes.AddPersistentVolume("executable-data")
            .WithCapacity("1Gi");

        builder.AddContainer("container", "nginx")
            .WithPersistentVolume(containerVolume, "/srv/container", env: "DATA_PATH");
        builder.AddExecutable("executable", "node", ".")
            .PublishAsDockerFile()
            .WithPersistentVolume(executableVolume, "/srv/executable", env: "DATA_PATH");

        var app = builder.Build();
        app.Run();

        var expectedFiles = new[]
        {
            "templates/container/config.yaml",
            "templates/container/statefulset.yaml",
            "templates/container-data/container-data.yaml",
            "templates/executable/config.yaml",
            "templates/executable/statefulset.yaml",
            "templates/executable-data/executable-data.yaml",
            "values.yaml",
        };

        SettingsTask settingsTask = default!;

        foreach (var expectedFile in expectedFiles)
        {
            var filePath = Path.Combine(workspace.Path, expectedFile);
            Assert.True(File.Exists(filePath), $"Expected publisher to emit {expectedFile}.");

            var content = await File.ReadAllTextAsync(filePath);
            AssertNoBuggyEmptyMappings(content);

            settingsTask = settingsTask is null
                ? Verify(content, "yaml")
                : settingsTask.AppendContentAsFile(content, "yaml");
        }

        await settingsTask;
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_FallsThroughForUnboundVolumes()
    {
        // A workload may declare both a bound and an unbound volume. The bound one
        // routes through the standalone PVC; the unbound one falls through to the
        // env-default storage type (here: emptyDir) so existing workloads are not
        // perturbed by this feature.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");

        var data = k8s.AddPersistentVolume("data")
            .WithStorageClass("managed-csi")
            .WithCapacity("5Gi");

        builder.AddContainer("service", "nginx")
            .WithVolume("data", "/var/lib/data")
            .WithVolume("scratch", "/srv/scratch")
            .WithPersistentVolume(data);

        var app = builder.Build();
        app.Run();

        var statefulSetPath = Path.Combine(workspace.Path, "templates", "service", "statefulset.yaml");
        Assert.True(File.Exists(statefulSetPath));

        var statefulSetContent = await File.ReadAllTextAsync(statefulSetPath);
        AssertNoBuggyEmptyMappings(statefulSetContent);

        var pvcPath = Path.Combine(workspace.Path, "templates", "data", "data.yaml");
        Assert.True(File.Exists(pvcPath));
        var pvcContent = await File.ReadAllTextAsync(pvcPath);
        Assert.DoesNotContain("{}", pvcContent);

        await Verify(statefulSetContent, "yaml")
            .AppendContentAsFile(pvcContent, "yaml");
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_ThrowsWhenBoundAcrossEnvironments()
    {
        // A persistent volume declared on one Kubernetes environment cannot be bound
        // by a workload assigned to a different environment: the two charts render
        // into separate namespaces/clusters, so the workload's claimName would
        // reference a PVC that does not exist alongside it. Fail fast at publish time
        // with a clear message rather than silently emitting broken YAML.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var envA = builder.AddKubernetesEnvironment("envA");
        var envB = builder.AddKubernetesEnvironment("envB");

        var data = envA.AddPersistentVolume("data").WithCapacity("5Gi");

        builder.AddContainer("service", "nginx")
            .WithComputeEnvironment(envB)
            .WithVolume("data", "/var/lib/data")
            .WithPersistentVolume(data);

        var app = builder.Build();
        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => app.RunAsync());
        Assert.Contains("service", ex.Message);
        Assert.Contains("envA", ex.Message);
        Assert.Contains("envB", ex.Message);
        Assert.Contains("data", ex.Message);
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_ReadOnlyFlag_PropagatesToVolumeMountAndPodVolume()
    {
        // The mount-path overload of WithPersistentVolume accepts an `isReadOnly`
        // parameter. That flag must reach both the container's volumeMounts[i].readOnly
        // (so the container sees the mount as read-only) AND the pod's
        // volumes[i].persistentVolumeClaim.readOnly (so Kubernetes enforces read-only
        // at the volume-source layer even if a co-scheduled container in the same
        // pod forgot to set the mount flag). Prior to this test, both emission
        // paths silently dropped the flag, so `isReadOnly: true` was a no-op.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        var k8s = builder.AddKubernetesEnvironment("env");

        var media = k8s.AddPersistentVolume("media")
            .WithStorageClass("azurefile-csi")
            .WithCapacity("50Gi")
            .WithAccessMode(PersistentVolumeAccessMode.ReadOnlyMany);

        builder.AddProject<TestProject>("api", launchProfileName: null)
            .WithPersistentVolume(media, "/srv/media", isReadOnly: true);

        var app = builder.Build();
        app.Run();

        var statefulSetPath = Path.Combine(workspace.Path, "templates", "api", "statefulset.yaml");
        Assert.True(File.Exists(statefulSetPath), $"Expected StatefulSet manifest at {statefulSetPath}");
        var content = await File.ReadAllTextAsync(statefulSetPath);
        AssertNoBuggyEmptyMappings(content);

        // Parse the emitted YAML and walk to the exact fields we care about so the
        // assertion isn't satisfied by a `readOnly:` on some unrelated field
        // (e.g. a securityContext) that happens to share the substring.
        var yaml = new YamlStream();
        using (var reader = new StringReader(content))
        {
            yaml.Load(reader);
        }

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var podSpec = (YamlMappingNode)root["spec"]["template"]["spec"];

        var securityContext = (YamlMappingNode)podSpec["securityContext"];
        Assert.Equal("2000", ((YamlScalarNode)securityContext["fsGroup"]).Value);
        Assert.Equal("OnRootMismatch", ((YamlScalarNode)securityContext["fsGroupChangePolicy"]).Value);

        // Container mount side: containers[0].volumeMounts[?(@.name == "media")].readOnly == true
        var container = (YamlMappingNode)((YamlSequenceNode)podSpec["containers"])[0];
        var volumeMount = ((YamlSequenceNode)container["volumeMounts"])
            .Cast<YamlMappingNode>()
            .Single(m => ((YamlScalarNode)m["name"]).Value == "media");
        Assert.Equal("true", ((YamlScalarNode)volumeMount["readOnly"]).Value);

        // Pod volume-source side: spec.volumes[?(@.name == "media")].persistentVolumeClaim.readOnly == true
        var podVolume = ((YamlSequenceNode)podSpec["volumes"])
            .Cast<YamlMappingNode>()
            .Single(v => ((YamlScalarNode)v["name"]).Value == "media");
        var pvcSource = (YamlMappingNode)podVolume["persistentVolumeClaim"];
        Assert.Equal("true", ((YamlScalarNode)pvcSource["readOnly"]).Value);
    }

    [Fact]
    public async Task PublishAsync_WithFirstClassPersistentVolume_ParameterOverloads_CaptureValuesInHelmChart()
    {
        // The parameterized overloads (WithStorageClass(ParameterResource),
        // WithCapacity(ParameterResource), WithVolumeAnnotation(key, ParameterResource))
        // go through the Helm placeholder / value-capture path: each parameter must
        // render into the PVC manifest as `{{ .Values.parameters.<pv-name>.<param> }}`
        // and land in values.yaml under `parameters.<pv-name>.<param>`. Literal-value
        // overloads never exercise this path, so a regression here could silently
        // break the generated PVC YAML or values.yaml without failing any other test.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        // Use unique parameter names per run to defeat any persistent state file lookup.
        var suffix = Guid.NewGuid().ToString("N");
        var storageClassName = $"storageclass{suffix}";
        var capacityName = $"capacity{suffix}";
        var backupTierName = $"backuptier{suffix}";

        var storageClassParam = builder.AddParameter(storageClassName);
        var capacityParam = builder.AddParameter(capacityName);
        var backupTierParam = builder.AddParameter(backupTierName);

        var k8s = builder.AddKubernetesEnvironment("env");

        var data = k8s.AddPersistentVolume("data")
            .WithStorageClass(storageClassParam)
            .WithCapacity(capacityParam)
            .WithAccessMode(PersistentVolumeAccessMode.ReadWriteOnce)
            .WithVolumeAnnotation("backup.example.com/tier", backupTierParam);

        builder.AddContainer("service", "nginx")
            .WithVolume("data", "/var/lib/data")
            .WithPersistentVolume(data);

        var app = builder.Build();
        app.Run();

        var pvcPath = Path.Combine(workspace.Path, "templates", "data", "data.yaml");
        Assert.True(File.Exists(pvcPath), $"Expected PVC manifest at {pvcPath}");
        var pvcContent = await File.ReadAllTextAsync(pvcPath);
        AssertNoBuggyEmptyMappings(pvcContent);

        // Every parameter must render as a Helm template reference scoped to the PV name,
        // not as a raw ReferenceExpression placeholder ("{0}") or an inlined literal.
        Assert.DoesNotContain("\"{0}\"", pvcContent);
        Assert.Contains($"{{{{ .Values.parameters.data.{storageClassName} }}}}", pvcContent);
        Assert.Contains($"{{{{ .Values.parameters.data.{capacityName} }}}}", pvcContent);
        Assert.Contains($"{{{{ .Values.parameters.data.{backupTierName} }}}}", pvcContent);

        var valuesPath = Path.Combine(workspace.Path, "values.yaml");
        Assert.True(File.Exists(valuesPath), $"Expected values.yaml at {valuesPath}");
        var valuesContent = await File.ReadAllTextAsync(valuesPath);

        // Consumers of the published Helm chart fill these in via --set / values overrides;
        // each parameter must appear under parameters.data.<name>: so `helm template`
        // won't substitute <no value>.
        var parametersBlockRegex = new System.Text.RegularExpressions.Regex(
            @"parameters:\s*[\r\n]+\s*data:\s*[\r\n]+(?:\s+\w+:.*[\r\n]+)*\s*" +
            System.Text.RegularExpressions.Regex.Escape(storageClassName) + @"\s*:");
        Assert.Matches(parametersBlockRegex, valuesContent);
        Assert.Matches(
            new System.Text.RegularExpressions.Regex(@"parameters:[\s\S]+data:[\s\S]+" +
                System.Text.RegularExpressions.Regex.Escape(capacityName) + @"\s*:"),
            valuesContent);
        Assert.Matches(
            new System.Text.RegularExpressions.Regex(@"parameters:[\s\S]+data:[\s\S]+" +
                System.Text.RegularExpressions.Regex.Escape(backupTierName) + @"\s*:"),
            valuesContent);
    }
    private static string? ReadStorageClassName(string workspacePath, string volumeName)
    {
        var claimPath = Path.Combine(workspacePath, "templates", volumeName, $"{volumeName}.yaml");
        var yaml = new YamlStream();
        using var reader = new StringReader(File.ReadAllText(claimPath));
        yaml.Load(reader);

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var spec = (YamlMappingNode)root["spec"];
        return spec.Children.TryGetValue("storageClassName", out var storageClass)
            ? ((YamlScalarNode)storageClass).Value
            : null;
    }

    /// <summary>
    /// Asserts that the rendered YAML does not contain known-buggy empty <c>{}</c>
    /// mappings that Kubernetes rejects on apply. Some <c>{}</c> mappings — such as
    /// <c>emptyDir: {}</c> — are valid Kubernetes shorthand and must be permitted.
    /// </summary>
    private static void AssertNoBuggyEmptyMappings(string content)
    {
        string[] buggyPatterns =
        [
            "volumeClaimRetentionPolicy: {}",
            "updateStrategy: {}",
            "rollingUpdate: {}",
            "dataSource: {}",
            "dataSourceRef: {}",
            "selector: {}",
            "claimRef: {}",
            "hostPath: {}",
            "local: {}",
            "nodeAffinity:",
        ];

        foreach (var pattern in buggyPatterns)
        {
            if (pattern == "nodeAffinity:")
            {
                // nodeAffinity is only buggy when followed by an empty `required: {}` block.
                Assert.DoesNotContain("required: {}", content);
            }
            else
            {
                Assert.DoesNotContain(pattern, content);
            }
        }
    }

    private sealed class TestProject : IProjectMetadata
    {
        public string ProjectPath => "another-path";

        public LaunchSettings? LaunchSettings { get; set; }
    }

    private sealed class TestProjectWithLaunchSettings : IProjectMetadata
    {
        public Dictionary<string, LaunchProfile>? Profiles { get; set; } = [];
        public string ProjectPath => "another-path";
        public LaunchSettings? LaunchSettings => new() { Profiles = Profiles! };

        public TestProjectWithLaunchSettings() => Profiles = new()
        {
            ["https"] = new()
            {
                CommandName = "Project",
                LaunchBrowser = true,
                ApplicationUrl = "http://localhost:5031;https://localhost:5032",
                EnvironmentVariables = new()
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development"
                }
            },
            ["http"] = new()
            {
                CommandName = "Project",
                LaunchBrowser = true,
                ApplicationUrl = "http://localhost:5031",
                EnvironmentVariables = new()
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development"
                }
            }
        };
    }
}
#pragma warning restore CS0618
