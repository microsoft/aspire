// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retain legacy ProjectResource Compose projection alongside executable/V2 deployment coverage.
#pragma warning disable ASPIRECOMPUTE003
#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001

using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Tests;
using Aspire.Hosting.Tests.Helpers;
using Aspire.Hosting.Tests.Publishing;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Service = Aspire.Hosting.Docker.Resources.ComposeNodes.Service;

namespace Aspire.Hosting.Docker.Tests;

public class DockerComposeTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task DockerComposeSetsComputeEnvironment()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose");

        // Add a container to the application
        var container = builder.AddContainer("service", "nginx");

        var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        Assert.Same(composeEnv.Resource, container.Resource.GetDeploymentTargetAnnotation()?.ComputeEnvironment);
    }

    [Fact]
    public void PublishingDockerComposeEnviromentPublishesFile()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        builder.AddDockerComposeEnvironment("docker-compose");

        // Add a container to the application
        builder.AddContainer("service", "nginx");

        var app = builder.Build();
        app.Run();

        var composeFile = Path.Combine(workspace.Path, "docker-compose.yaml");
        Assert.True(File.Exists(composeFile), "Docker Compose file was not created.");
    }

    [Fact]
    public async Task DockerComposeOnlyExposesExternalEndpoints()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        builder.AddDockerComposeEnvironment("docker-compose");

        // Add a container with both external and non-external endpoints
        builder.AddContainer("service", "nginx")
               .WithEndpoint(scheme: "http", port: 8080, name: "internal")  // Non-external endpoint
               .WithEndpoint(scheme: "http", port: 8081, name: "external", isExternal: true); // External endpoint

        var app = builder.Build();
        app.Run();

        var composeFile = Path.Combine(workspace.Path, "docker-compose.yaml");
        Assert.True(File.Exists(composeFile), "Docker Compose file was not created.");

        var composeContent = File.ReadAllText(composeFile);

        await Verify(composeContent, "yaml");
    }

    [Fact]
    public async Task PublishAsDockerComposeService_ThrowsIfNoEnvironment()
    {
        static async Task RunTest(Action<IDistributedApplicationBuilder> action)
        {
            using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
            // Do not add AddDockerComposeEnvironment

            action(builder);

            using var app = builder.Build();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteBeforeStartHooksAsync(app, default));

            Assert.Contains("there are no 'DockerComposeEnvironmentResource' resources", ex.Message);
        }

        await RunTest(builder =>
            builder.AddProject<Projects.ServiceA>("ServiceA")
                .PublishAsDockerComposeService((_, _) => { }));

        await RunTest(builder =>
            builder.AddDotnetProject("ServiceA", new Projects.ServiceA().ProjectPath, options => options.ExcludeLaunchProfile = true)
                .PublishAsDockerComposeService((_, _) => { }));

        await RunTest(builder =>
            builder.AddContainer("api", "myimage")
                .PublishAsDockerComposeService((_, _) => { }));

        await RunTest(builder =>
            builder.AddExecutable("exe", "path/to/executable", ".")
                .PublishAsDockerFile()
                .PublishAsDockerComposeService((_, _) => { }));
    }

    [Fact]
    public async Task ValidateDockerCompose_DoesNotThrowInRunMode()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/16940.
        // In run mode, AddDockerComposeEnvironment does not add the env resource to the model.
        // If a compute resource still ends up with a DockerComposeServiceCustomizationAnnotation
        // (e.g. via WithAnnotation), the validation step should not throw at 'aspire run' time —
        // PublishAs* customizations are only meaningful at publish/deploy time.
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        builder.AddDockerComposeEnvironment("docker-compose");

        builder.AddContainer("api", "myimage")
            .WithAnnotation(new DockerComposeServiceCustomizationAnnotation((_, _) => { }));

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);
    }

    [Fact]
    public async Task MultipleDockerComposeEnvironmentsSupported()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var outputPath = Path.Combine(workspace.Path, "output");

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var env1 = builder.AddDockerComposeEnvironment("env1");
        var env2 = builder.AddDockerComposeEnvironment("env2");

        builder.AddContainer("api1", "myimage")
            .WithComputeEnvironment(env1);

        builder.AddContainer("api2", "myimage")
            .WithComputeEnvironment(env2);

        using var app = builder.Build();

        // Publishing will stop the app when it is done
        await app.RunAsync();

        await VerifyDirectory(outputPath);
    }

    [Fact]
    public async Task DashboardWithForwardedHeadersWritesEnvVar()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        builder.AddDockerComposeEnvironment("env")
               .WithDashboard(d => d.WithForwardedHeaders());

        // Add a sample service to force compose generation
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        app.Run();

        var composeFile = Path.Combine(workspace.Path, "docker-compose.yaml");
        Assert.True(File.Exists(composeFile), "Docker Compose file was not created.");
        var composeContent = File.ReadAllText(composeFile);

        await Verify(composeContent, "yaml");
    }

    [Fact]
    public async Task DockerSwarmDeploymentLabelsSerializedCorrectly()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        builder.AddDockerComposeEnvironment("swarm-env");

        // Add a service with Docker Swarm deployment labels
        builder.AddContainer("my-service", "my-image:latest")
            .PublishAsDockerComposeService((resource, service) =>
            {
                service.Deploy = new Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm.Deploy
                {
                    Labels = new Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm.LabelSpecs
                    {
                        ["com.example.foo"] = "bar",
                        ["com.example.env"] = "production"
                    }
                };
            });

        using var app = builder.Build();
        app.Run();

        var composeFile = Path.Combine(workspace.Path, "docker-compose.yaml");
        Assert.True(File.Exists(composeFile), "Docker Compose file was not created.");
        var composeContent = File.ReadAllText(composeFile);

        // Verify the deployment labels are serialized as direct key-value pairs
        // instead of nested under "additional_labels"
        await Verify(composeContent, "yaml");
    }

    [Fact]
    public async Task DockerSwarmUpdateConfigSerializedCorrectly()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        builder.AddDockerComposeEnvironment("swarm-env");

        builder.AddContainer("my-service", "my-image:latest")
            .PublishAsDockerComposeService((resource, service) =>
            {
                service.Deploy = new Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm.Deploy
                {
                    UpdateConfig = new Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm.UpdateConfig
                    {
                        Parallelism = 2,
                        Delay = "10s",
                        FailureAction = "rollback",
                        Monitor = "5s",
                        MaxFailureRatio = 0.3,
                        Order = "start-first"
                    }
                };
            });

        using var app = builder.Build();
        app.Run();

        var composeFile = Path.Combine(workspace.Path, "docker-compose.yaml");
        Assert.True(File.Exists(composeFile), "Docker Compose file was not created.");
        var composeContent = File.ReadAllText(composeFile);

        await Verify(composeContent, "yaml");
    }

    [Fact]
    public async Task GetHostAddressExpression()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var env = builder.AddDockerComposeEnvironment("env");

        var project = builder
            .AddProject<Projects.ServiceA>("Project1", launchProfileName: null)
            .WithHttpEndpoint();

        var endpointReferenceEx = env.Resource.GetHostAddressExpression(project.GetEndpoint("http"));
        Assert.NotNull(endpointReferenceEx);

        Assert.Equal("project1", endpointReferenceEx.Format);
        Assert.Empty(endpointReferenceEx.ValueProviders);
    }

    private sealed class MockImageBuilder : IResourceContainerImageManager
    {
        public bool BuildImageCalled { get; private set; }

        public Task BuildImageAsync(IResource resource, CancellationToken cancellationToken = default)
        {
            BuildImageCalled = true;
            return Task.CompletedTask;
        }

        public Task BuildImagesAsync(IEnumerable<IResource> resources, CancellationToken cancellationToken = default)
        {
            BuildImageCalled = true;
            return Task.CompletedTask;
        }

        public Task PushImageAsync(IResource resource, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("RotatedPassword", null, "RotatedPassword")]
    [InlineData("rotated/@%$", "", "rotated%2F%40%25%24")]
    [InlineData("rotated/secret", "rotated%2fsecret", null)]
    public async Task DeployEncodesShellPasswordOverrideForCompose(string password, string? encodedOverride, string? expectedOverride)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        var runtime = new FakeContainerRuntime();
        builder.Services.AddFakeContainerRuntime(runtime);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();
        builder.AddDockerComposeEnvironment("env").WithDashboard(false);

        // Use a unique key so other AppHosts running in this process cannot pick up the override.
        var name = $"password-{Guid.NewGuid():N}";
        var key = name.ToUpperInvariant().Replace('-', '_');
        var encodedKey = $"{key}_URI_ENCODED";
        var parameter = builder.AddParameter(name, "original", secret: true);
        builder.AddContainer("client", "redis:8")
            .WithEnvironment("PASSWORD", parameter)
            .WithEnvironment("CACHE_URI", ReferenceExpression.Create($"redis://:{parameter:uri}@cache:6379"));
        using var app = builder.Build();

        try
        {
            Environment.SetEnvironmentVariable(key, password);
            Environment.SetEnvironmentVariable(encodedKey, encodedOverride);
            await app.RunAsync();

            var context = Assert.IsType<ComposeOperationContext>(runtime.LastComposeUpContext);
            if (expectedOverride is null)
            {
                // Compose inherits the explicit encoded value directly from the shell.
                Assert.Empty(context.EnvironmentVariables);
            }
            else
            {
                var entry = Assert.Single(context.EnvironmentVariables);
                Assert.Equal(encodedKey, entry.Key);
                Assert.Equal(expectedOverride, entry.Value);
            }

            Assert.Equal(encodedOverride, Environment.GetEnvironmentVariable(encodedKey));
            var file = EnvFile.Load(context.EnvFilePath!);
            Assert.Equal("original", file.Entries[key].Value);
            Assert.Equal("${" + key + "-original}", file.Entries[$"{encodedKey}_DEFAULT"].Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable(encodedKey, null);
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task DockerComposeProjectNameIncludesAppHostShaInArguments()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var testSink = new TestSink();

        // Set a known AppHost SHA in configuration
        const string testSha = "ABC123DEF456789ABCDEF123456789ABCDEF123456789ABCDEF123456789ABC";

        // Helper to create a builder with the same configuration
        IDistributedApplicationTestingBuilder CreateBuilder(string step)
        {
            var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: step);

            // Add TestLoggerProvider to capture logs during publish, set minimum level to Debug
            builder.Services.AddLogging(logging =>
            {
                logging.AddProvider(new TestLoggerProvider(testSink));
                logging.SetMinimumLevel(LogLevel.Debug);
            });

            builder.Configuration["AppHost:PathSha256"] = testSha;
            builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

            builder.AddDockerComposeEnvironment("my-environment");
            builder.AddContainer("service", "nginx");

            return builder;
        }

        try
        {
            // Deploy the application
            using (var deployApp = CreateBuilder(WellKnownPipelineSteps.Deploy).Build())
            {
                await deployApp.RunAsync();
            }

            // Verify that docker-compose.yaml was created
            var composePath = Path.Combine(workspace.Path, "docker-compose.yaml");
            Assert.True(File.Exists(composePath));

            // Check for docker compose up command with project name
            var expectedProjectName = "aspire-my-environment-abc123de";

            var logMessages = testSink.Writes.Select(w => w.Message).ToList();
            Assert.Contains(logMessages, msg =>
                msg != null &&
                msg.Contains("compose", StringComparison.OrdinalIgnoreCase) &&
                msg.Contains("--project-name", StringComparison.OrdinalIgnoreCase) &&
                msg.Contains(expectedProjectName, StringComparison.OrdinalIgnoreCase) &&
                msg.Contains("up", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            // Clean up using the built-in docker-compose-down pipeline step
            using var cleanupApp = CreateBuilder("docker-compose-down-my-environment").Build();
            await cleanupApp.RunAsync();
        }
    }

    [Fact]
    public async Task DashboardPrintSummaryStepIsCreatedAndWiredCorrectly()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Diagnostics);
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);

        // Add a Docker Compose environment with dashboard enabled (default)
        builder.AddDockerComposeEnvironment("env")
               .WithDashboard();

        // Add a sample service to force compose generation
        builder.AddContainer("api", "myimage");

        using var app = builder.Build();
        await app.RunAsync();

        // In diagnostics mode, just verify the dashboard print step is created
        var logs = mockActivityReporter.LoggedMessages
                        .Where(s => s.StepTitle == "diagnostics")
                        .Select(s => s.Message)
                        .ToList();

        // Verify the dashboard print-summary step exists (named after the dashboard resource)
        Assert.Contains(logs, msg => msg.Contains("print-env-dashboard-summary"));

        // Verify it depends on docker-compose-up-env
        var stepDependencyLines = logs.Where(l => l.Contains("print-env-dashboard-summary")).ToList();
        Assert.Contains(stepDependencyLines, msg => msg.Contains("docker-compose-up-env"));
    }

    [Theory]
    [InlineData(null, 51324, "Docker", false)]
    [InlineData(23456, 23456, "Docker", true)]
    [InlineData(18889, 18889, "Docker", false)]
    [InlineData(null, 51324, "Podman", false)]
    [InlineData(null, 51324, "Podman", true)]
    public async Task DeployWithDashboard_PrintsLoginInstructions(int? hostPort, int publishedPort, string runtimeName, bool withEnvFile)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        var runtime = new FakeContainerRuntime(name: runtimeName)
        {
            ComposeServices =
            [
                new()
                {
                    Service = "env-dashboard",
                    Publishers =
                    [
                        new() { TargetPort = 18889, PublishedPort = 51325 },
                        new() { TargetPort = 18890, PublishedPort = 51326 },
                        new() { TargetPort = 18888, PublishedPort = 51327, Protocol = "udp" },
                        new() { TargetPort = 18888, PublishedPort = publishedPort, Protocol = "TCP" }
                    ]
                },
                new() { Service = "api", Publishers = [new() { TargetPort = 80, PublishedPort = 23457 }] }
            ]
        };

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Configuration["AppHost:PathSha256"] = "ABC123DEF4567890";
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();

        builder.AddDockerComposeEnvironment("Env")
            .WithDashboard(dashboard =>
            {
                if (hostPort is not null)
                {
                    dashboard.WithHostPort(hostPort);
                }

                dashboard.WithEndpoint("otlp-grpc", endpoint => endpoint.IsExternal = true)
                    .WithEndpoint("otlp-http", endpoint => endpoint.IsExternal = true);
            });
        var api = builder.AddContainer("api", "nginx:alpine")
            .WithEndpoint(scheme: "http", targetPort: 80, isExternal: true);
        if (withEnvFile)
        {
            api.WithEnvironment("SETTING", builder.AddParameter("setting", "value"));
        }

        using var app = builder.Build();
        await app.RunAsync();

        Assert.Equal(withEnvFile, File.Exists(Path.Combine(workspace.Path, ".env.Production")));
        Assert.NotNull(reporter.PipelineSummary);
        await Verify(new
        {
            Summary = reporter.PipelineSummary.OrderBy(item => item.Key),
            DashboardLogs = reporter.LoggedMessages
                .Where(log => log.StepTitle == "print-Env-dashboard-summary")
                .Select(log => log.Message)
        }).UseParameters(hostPort, publishedPort, runtimeName, withEnvFile)
            .ScrubLinesWithReplace(line => line.Replace(workspace.Path, "<compose-output>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null, "browser-token")]
    [InlineData("DASHBOARD__FRONTEND__AUTHMODE", "OpenIdConnect", "oidc")]
    [InlineData("Dashboard:Frontend:AuthMode", "OpenIdConnect", "oidc")]
    [InlineData("DASHBOARD__FRONTEND__AUTHMODE", "Unsecured", "anonymous")]
    [InlineData("ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS", "true", "anonymous")]
    [InlineData("DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS", "1", "anonymous")]
    [InlineData("ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS", "false", "browser-token")]
    [InlineData("ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT", "true", "token-unavailable")]
    [InlineData("DOTNET_DASHBOARD__FRONTEND__AUTHMODE", "OpenIdConnect", "oidc")]
    [InlineData("ASPNETCORE_DASHBOARD__FRONTEND__AUTHMODE", "OpenIdConnect", "oidc")]
    [InlineData("ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT", "", "browser-token")]
    [InlineData("ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT", "invalid", "browser-token")]
    [InlineData("ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT", "${SUPPRESS_TOKEN}", "token-unknown")]
    [InlineData("Logging__Console__LogLevel__Default", "None", "token-unknown")]
    [InlineData("Logging__LogLevel__Aspire.Dashboard.DashboardWebApplication", "Warning", "token-unknown")]
    [InlineData("ASPNETCORE_Logging__Console__LogLevel__Default", "None", "token-unknown")]
    [InlineData("ASPIRE_DASHBOARD_CONFIG_FILE_PATH", "/config/dashboard.json", "unknown")]
    [InlineData("DASHBOARD__FRONTEND__AUTHMODE", "${AUTH_MODE}", "unknown")]
    public async Task DashboardLoginGuidanceMatchesAuthenticationMode(string? name, string? value, string expectedMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        var runtime = new FakeContainerRuntime(name: "Docker")
        {
            ComposeServices =
            [
                new()
                {
                    Service = "env-dashboard",
                    Publishers = [new() { TargetPort = 18888, PublishedPort = 51324 }]
                }
            ]
        };

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Configuration["AppHost:PathSha256"] = "ABC123DEF4567890";
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();

        builder.AddDockerComposeEnvironment("env")
            .WithDashboard(dashboard =>
            {
                if (name is not null)
                {
                    dashboard.WithEnvironment(name, value);
                }
            })
            .ConfigureComposeFile(file => file.Services["env-dashboard"].Logging = new Logging { Driver = "json-file" });

        using var app = builder.Build();
        await app.RunAsync();

        var command = "docker compose --file docker-compose.yaml --project-name aspire-env-abc123de logs --follow env-dashboard";
        var expectedInstructions = expectedMode switch
        {
            "browser-token" => $"The dashboard uses browser-token authentication. Run `{command}` from `{workspace.Path}`, wait for the login URL, copy its login token (the `t` query value), and paste it into the login page at [http://localhost:51324](http://localhost:51324). The URL in the logs uses the container port. Press Ctrl+C to stop following logs.",
            "token-unavailable" => "The dashboard uses browser-token authentication, but its login token is unavailable from the container logs because token output or container logging is disabled. Configure `DASHBOARD__FRONTEND__BROWSERTOKEN` with a known token, redeploy, and enter that token at [http://localhost:51324](http://localhost:51324).",
            "token-unknown" => $"The dashboard uses browser-token authentication. If token output and container logging are enabled at runtime, run `{command}` from `{workspace.Path}` and wait for its login URL. Copy the token (the `t` query value) into the login page at [http://localhost:51324](http://localhost:51324); the URL in the container logs uses the container port. Press Ctrl+C to stop following logs.",
            "oidc" => "The dashboard uses OpenID Connect authentication. Open [http://localhost:51324](http://localhost:51324) and sign in with your identity provider.",
            "anonymous" => "The dashboard allows anonymous access. Open [http://localhost:51324](http://localhost:51324); no login token is needed.",
            _ => $"Open [http://localhost:51324](http://localhost:51324) and sign in using the configured authentication method. If browser-token authentication is enabled and token output and container logging are available, run `{command}` from `{workspace.Path}` and wait for its login URL. Copy the token (the `t` query value) into the published login page; the URL in the container logs uses the container port. Press Ctrl+C to stop following logs."
        };

        Assert.NotNull(reporter.PipelineSummary);
        Assert.Collection(reporter.PipelineSummary.OrderBy(item => item.Key),
            item =>
            {
                Assert.Equal("env-dashboard", item.Key);
                Assert.Equal("http://localhost:51324", item.Value);
                Assert.False(item.EnableMarkdown);
            },
            item =>
            {
                Assert.Equal("env-dashboard login", item.Key);
                Assert.Equal(expectedInstructions, item.Value);
                Assert.True(item.EnableMarkdown);
            });
    }

    [Theory]
    [InlineData("OpenIdConnect", "false", "true", "true", "OpenIdConnect")]
    [InlineData("OpenIdConnect", null, null, "true", "OpenIdConnect")]
    [InlineData("Unsecured", null, null, "true", "Anonymous")]
    [InlineData("BrowserToken", "true", "true", "true", "Anonymous")]
    [InlineData("BrowserToken", "", "true", null, "Anonymous")]
    [InlineData("BrowserToken", "invalid", "true", null, "Anonymous")]
    [InlineData("BrowserToken", "${ALLOW_ANONYMOUS}", "true", null, "Unknown")]
    [InlineData("BrowserToken", "false", "true", null, "BrowserToken")]
    public void DashboardLoginSettingsResolveAuthenticationBeforeTokenOutput(
        string authMode, string? anonymous, string? legacyAnonymous, string? suppressToken, string expectedMode)
    {
        var service = new Service { Name = "dashboard", Logging = new Logging { Driver = "json-file" } };
        service.Environment["DASHBOARD__FRONTEND__AUTHMODE"] = authMode;
        if (anonymous is not null)
        {
            service.Environment["ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS"] = anonymous;
        }
        if (legacyAnonymous is not null)
        {
            service.Environment["DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS"] = legacyAnonymous;
        }
        if (suppressToken is not null)
        {
            service.Environment["ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT"] = suppressToken;
        }

        var settings = DockerComposeServiceResource.GetDashboardLoginSettings(service);
        Assert.Equal(Enum.Parse<DockerComposeServiceResource.DashboardLoginMode>(expectedMode), settings.Mode);
        Assert.Equal(suppressToken is null, settings.TokenAvailableInLogs);
    }

    [Theory]
    [InlineData(null, "OpenIdConnect", "Unsecured", "OpenIdConnect")]
    [InlineData("Unsecured", "OpenIdConnect", "BrowserToken", "Anonymous")]
    [InlineData(null, null, "OpenIdConnect", "OpenIdConnect")]
    public void DashboardLoginSettingsUseHostConfigurationPrecedence(
        string? unprefixedMode, string? dotnetMode, string aspnetcoreMode, string expectedMode)
    {
        var service = new Service { Name = "dashboard" };
        service.Environment["ASPNETCORE_DASHBOARD__FRONTEND__AUTHMODE"] = aspnetcoreMode;
        if (dotnetMode is not null)
        {
            service.Environment["DOTNET_DASHBOARD__FRONTEND__AUTHMODE"] = dotnetMode;
        }
        if (unprefixedMode is not null)
        {
            service.Environment["DASHBOARD__FRONTEND__AUTHMODE"] = unprefixedMode;
        }

        Assert.Equal(Enum.Parse<DockerComposeServiceResource.DashboardLoginMode>(expectedMode),
            DockerComposeServiceResource.GetDashboardLoginSettings(service).Mode);
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("config")]
    [InlineData("secret")]
    public void DashboardLoginSettingsTreatMountedConfigurationAsUnknown(string mountType)
    {
        var service = new Service { Name = "dashboard" };
        switch (mountType)
        {
            case "volume":
                service.Volumes.Add(new Volume { Name = "config", Source = "./config", Target = "/app", Type = "bind" });
                break;
            case "config":
                service.Configs.Add(new ConfigReference { Source = "settings", Target = "/app/appsettings.json" });
                break;
            case "secret":
                service.Secrets.Add(new SecretReference { Source = "settings", Target = "/app/appsettings.json" });
                break;
        }

        var settings = DockerComposeServiceResource.GetDashboardLoginSettings(service);
        Assert.Equal(DockerComposeServiceResource.DashboardLoginMode.Unknown, settings.Mode);
        Assert.Null(settings.TokenAvailableInLogs);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("fluentd", null)]
    [InlineData("syslog", null)]
    [InlineData("${LOGGING_DRIVER}", null)]
    [InlineData("json-file", true)]
    [InlineData("local", true)]
    [InlineData("none", false)]
    public void DashboardLoginSettingsAccountForLoggingDriverReadSupport(string? driver, bool? expectedAvailability)
    {
        var service = new Service
        {
            Name = "dashboard",
            Logging = driver is null ? null : new Logging { Driver = driver, Options = { ["cache-disabled"] = "true" } }
        };

        var settings = DockerComposeServiceResource.GetDashboardLoginSettings(service);
        Assert.Equal(DockerComposeServiceResource.DashboardLoginMode.BrowserToken, settings.Mode);
        Assert.Equal(expectedAvailability, settings.TokenAvailableInLogs);
    }

    [Theory]
    [InlineData("OpenIdConnect", false)]
    [InlineData("Unsecured", false)]
    [InlineData("BrowserToken", true)]
    public async Task DashboardLoginGuidanceUsesSerializedComposeSettings(string authMode, bool disableLogging)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        var runtime = new FakeContainerRuntime(name: "Docker")
        {
            ComposeServices = [new() { Service = "env-dashboard", Publishers = [new() { TargetPort = 18888, PublishedPort = 51324 }] }]
        };
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();

        Service? capturedService = null;
        var environment = builder.AddDockerComposeEnvironment("env")
            .WithDashboard()
            .ConfigureComposeFile(file =>
            {
                capturedService = file.Services["env-dashboard"];
                capturedService.Environment["DASHBOARD__FRONTEND__AUTHMODE"] = authMode;
                capturedService.Logging = disableLogging ? new Logging { Driver = "none" } : null;
            });
        environment.Resource.Annotations.Add(new PipelineStepAnnotation(_ =>
        [
            new PipelineStep
            {
                Name = "mutate-retained-compose",
                DependsOnSteps = ["publish-env"],
                RequiredBySteps = ["prepare-env"],
                Action = _ =>
                {
                    Assert.NotNull(capturedService);
                    capturedService.Environment["DASHBOARD__FRONTEND__AUTHMODE"] = "Other";
                    capturedService.Logging = null;
                    return Task.CompletedTask;
                }
            }
        ]));

        using var app = builder.Build();
        await app.RunAsync();

        Assert.NotNull(reporter.PipelineSummary);
        await Verify(reporter.PipelineSummary.OrderBy(item => item.Key)).UseParameters(authMode, disableLogging);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("127.0.0.2", false)]
    [InlineData("::1", false)]
    [InlineData("127.0.0.2", true)]
    public async Task DashboardLoginGuidanceUsesPublishedBrowserBinding(string? hostAddress, bool internalBrowser)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        var runtime = new FakeContainerRuntime(name: "Docker")
        {
            ComposeServices =
            [
                new()
                {
                    Service = "env-dashboard",
                    Publishers = [new() { HostAddress = hostAddress, TargetPort = 18888, PublishedPort = 51324 }]
                }
            ]
        };
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Configuration["AppHost:PathSha256"] = "ABC123DEF4567890";
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();
        builder.AddDockerComposeEnvironment("env")
            .WithDashboard(dashboard =>
            {
                if (internalBrowser)
                {
                    dashboard.WithHostPort(null);
                }
            })
            .ConfigureComposeFile(file =>
            {
                file.Services["env-dashboard"].Ports = ["51324:18888"];
                file.Services["env-dashboard"].Logging = new Logging { Driver = "json-file" };
            });

        using var app = builder.Build();
        await app.RunAsync();

        Assert.NotNull(reporter.PipelineSummary);
        await Verify(reporter.PipelineSummary.OrderBy(item => item.Key)).UseParameters(hostAddress, internalBrowser)
            .ScrubLinesWithReplace(line => line.Replace(workspace.Path, "<compose-output>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ServiceEndpointSummaryMatchesContainerPortBeforeHostPort()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        var runtime = new FakeContainerRuntime(name: "Docker")
        {
            ComposeServices =
            [
                new()
                {
                    Service = "api",
                    Publishers = [new() { TargetPort = 80, PublishedPort = 51324 }, new() { TargetPort = 443, PublishedPort = 51325 }]
                }
            ]
        };
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();
        builder.AddDockerComposeEnvironment("env").WithDashboard(false);
        builder.AddContainer("api", "nginx:alpine")
            .WithEndpoint(name: "http", scheme: "http", port: 443, targetPort: 80, isExternal: true)
            .WithEndpoint(name: "https", scheme: "https", port: 80, targetPort: 443, isExternal: true);

        using var app = builder.Build();
        await app.RunAsync();

        Assert.NotNull(reporter.PipelineSummary);
        await Verify(reporter.PipelineSummary.OrderBy(item => item.Key));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task DeployWithoutExposedDashboard_OmitsLoginInstructions(bool dashboardEnabled, bool dashboardExposed, bool telemetryExposed)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var reporter = new TestPipelineActivityReporter(outputHelper);
        List<ComposeServicePort> dashboardPublishers = telemetryExposed
            ? [new() { TargetPort = 18889, PublishedPort = 51325 }, new() { TargetPort = 18890, PublishedPort = 51326 }]
            : [];
        if (dashboardExposed)
        {
            dashboardPublishers.Add(new() { TargetPort = 18888, PublishedPort = 51324, Protocol = "udp" });
        }

        var runtime = new FakeContainerRuntime(name: "Docker")
        {
            ComposeServices =
            [
                new()
                {
                    Service = "env-dashboard",
                    Publishers = dashboardPublishers
                },
                new() { Service = "api", Publishers = [new() { TargetPort = 80, PublishedPort = 23457 }] }
            ]
        };

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(runtime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(runtime);
        builder.Services.AddSingleton<IPipelineActivityReporter>(reporter);
        builder.Services.AddSingleton<IDeploymentStateManager, InMemoryDeploymentStateManager>();

        var environment = builder.AddDockerComposeEnvironment("env")
            .WithDashboard(dashboard =>
            {
                if (dashboardExposed)
                {
                    dashboard.WithHostPort(18889);
                }

                if (!dashboardExposed)
                {
                    dashboard.WithHostPort(null);
                }

                if (telemetryExposed)
                {
                    dashboard.WithEndpoint("otlp-grpc", endpoint => endpoint.IsExternal = true)
                        .WithEndpoint("otlp-http", endpoint => endpoint.IsExternal = true);
                }
            });
        environment.WithDashboard(dashboardEnabled);
        builder.AddContainer("api", "nginx:alpine")
            .WithEndpoint(scheme: "http", targetPort: 80, isExternal: true);

        using var app = builder.Build();
        await app.RunAsync();

        await Verify(new
        {
            Summary = reporter.PipelineSummary?.OrderBy(item => item.Key),
            DashboardLogs = reporter.LoggedMessages
                .Where(log => log.StepTitle == "print-env-dashboard-summary")
                .Select(log => log.Message)
        }).UseParameters(dashboardEnabled, dashboardExposed, telemetryExposed);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    [ActiveIssue("https://github.com/microsoft/aspire/issues/15078", typeof(PlatformDetection), nameof(PlatformDetection.IsRunningFromAzdo))]
    public async Task DeployWithDashboard_PrintsDashboardAndServiceEndpoints()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        // Use a unique project name to avoid conflicts with other tests
        var projectId = Guid.NewGuid().ToString("N")[..8];

        // Docker publishes the host port on all interfaces, so probe 0.0.0.0. The helper's default range is below the
        // OS ephemeral range, where port-0 listeners and Docker's own host-port allocation can claim ports at any time.
        var hostPort = await Network.GetAvailablePortAsync(address: IPAddress.Any.ToString());
        outputHelper.WriteLine($"Using random host port: {hostPort}");

        // Helper to create a builder with the same configuration
        IDistributedApplicationTestingBuilder CreateBuilder(string step)
        {
            var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: step);
            builder.Configuration["AppHost:PathSha256"] = projectId;
            builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
            builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);
            builder.Services.AddLogging(logging => logging.AddXunit(outputHelper));

            // Add a Docker Compose environment with dashboard enabled
            builder.AddDockerComposeEnvironment("env")
                   .WithDashboard();

            // Add a container with an external endpoint
            // Use explicit port mapping so the URL can be displayed
            builder.AddContainer("nginx", "nginx:alpine")
                   .WithEndpoint(scheme: "http", port: hostPort, targetPort: 80, name: "http", isExternal: true);

            return builder;
        }

        try
        {
            // Deploy the application
            using (var deployApp = CreateBuilder(WellKnownPipelineSteps.Deploy).Build())
            {
                await deployApp.RunAsync();
            }

            // Verify the dashboard endpoint was logged
            var dashboardLogs = mockActivityReporter.LoggedMessages
                .Where(l => l.StepTitle.Contains("print-env-dashboard-summary", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Message)
                .ToList();

            outputHelper.WriteLine("Dashboard logs:");
            foreach (var log in dashboardLogs)
            {
                outputHelper.WriteLine($"  {log}");
            }

            Assert.Contains(dashboardLogs, msg => msg.Contains("env-dashboard"));

            Assert.NotNull(mockActivityReporter.PipelineSummary);
            var dashboardAddress = new Uri(mockActivityReporter.PipelineSummary.Single(item => item.Key == "env-dashboard").Value);
            var loginInstructions = mockActivityReporter.PipelineSummary.Single(item => item.Key == "env-dashboard login").Value;
            // Guidance wraps the full command in backticks: `docker compose ... logs --follow env-dashboard`.
            var command = Regex.Match(loginInstructions, "`(?<command>[^`]+ compose [^`]+)`").Groups["command"].Value;
            Assert.NotEmpty(command);
            var executableEnd = command.IndexOf(' ');
            var tokenSource = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (logsTask, logsProcess) = ProcessUtil.Run(new ProcessSpec(command[..executableEnd])
            {
                Arguments = command[(executableEnd + 1)..],
                WorkingDirectory = workspace.Path,
                // Disposing intentionally interrupts the follower once its token has been observed.
                ThrowOnNonZeroReturnCode = false,
                OnOutputData = line =>
                {
                    // Container logs contain a login URL such as http://[::]:18888/login?t=<token>.
                    // Only the query token is reusable; the published host and port come from the summary.
                    var match = Regex.Match(line, @"https?://\S+/login\?t=(?<token>[^&\s]+)");
                    if (match.Success)
                    {
                        tokenSource.TrySetResult(match.Groups["token"].Value);
                    }
                }
            });
            string token;
            await using (logsProcess)
            {
                var completed = await Task.WhenAny(tokenSource.Task, logsTask)
                    .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                Assert.Same(tokenSource.Task, completed);
                token = await tokenSource.Task;
            }

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = dashboardAddress };
            using var unauthenticated = await client.GetAsync("/structuredlogs", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, unauthenticated.StatusCode);
            Assert.NotNull(unauthenticated.Headers.Location);
            Assert.Equal("/login", new Uri(dashboardAddress, unauthenticated.Headers.Location).AbsolutePath);
            using var login = await client.GetAsync($"/login?t={token}", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.NotEmpty(handler.CookieContainer.GetCookies(dashboardAddress));
            using var authenticated = await client.GetAsync("/structuredlogs", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);

            // Verify the nginx endpoint was logged
            var nginxLogs = mockActivityReporter.LoggedMessages
                .Where(l => l.StepTitle.Contains("print-nginx-summary", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Message)
                .ToList();

            outputHelper.WriteLine("Nginx logs:");
            foreach (var log in nginxLogs)
            {
                outputHelper.WriteLine($"  {log}");
            }

            Assert.Contains(nginxLogs, msg => msg.Contains("nginx"));
            Assert.Contains(nginxLogs, msg => msg.Contains(hostPort.ToString())); // Verify the explicit port mapping is displayed
        }
        finally
        {
            // Clear the reporter to capture cleanup activity
            mockActivityReporter.Clear();

            // Clean up using the built-in docker-compose-down pipeline step
            outputHelper.WriteLine("Running cleanup: docker-compose-down-env step");
            using var cleanupApp = CreateBuilder("docker-compose-down-env").Build();
            await cleanupApp.RunAsync();

            // Verify the docker-compose-down step was executed
            var downSteps = mockActivityReporter.CreatedSteps
                .Where(s => s.Contains("docker-compose-down", StringComparison.OrdinalIgnoreCase))
                .ToList();

            outputHelper.WriteLine("Cleanup steps:");
            foreach (var step in mockActivityReporter.CreatedSteps)
            {
                outputHelper.WriteLine($"  {step}");
            }

            Assert.Contains(downSteps, s => s.Contains("docker-compose-down-env", StringComparison.OrdinalIgnoreCase));
            outputHelper.WriteLine("Cleanup complete");
        }
    }

    [Fact]
    public async Task FullRemoteImageName_WithNoRegistry_UsesLocalImageName()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose");

        var project = builder.AddProject<Projects.ServiceA>("servicea");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // With no registry, the local container registry is used which has an empty endpoint
        // This results in just the image name and tag
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        // The format should be just "imageName:tag" with no registry prefix
        Assert.Equal("servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_WithSingleRegistry_UsesRegistryEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var registry = builder.AddContainerRegistry("docker-hub", "docker.io", "myuser");
        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(registry);

        var project = builder.AddProject<Projects.ServiceA>("servicea");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // With a registry, the full image name includes the registry endpoint and repository
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("docker.io/myuser/servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_WithSingleRegistry_NoWithContainerRegistry_UsesRegistryEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose");
        var registry = builder.AddContainerRegistry("docker-hub", "docker.io", "myuser");

        var project = builder.AddProject<Projects.ServiceA>("servicea");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // With a registry, the full image name includes the registry endpoint and repository
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("docker.io/myuser/servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_WithSingleRegistryNoRepository_UsesRegistryEndpointWithoutRepository()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var registry = builder.AddContainerRegistry("acr", "myregistry.azurecr.io");
        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(registry);

        var project = builder.AddProject<Projects.ServiceA>("servicea");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // With a registry without repository, the full image name includes just the registry endpoint
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("myregistry.azurecr.io/servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_WithMultipleRegistries_ResourceWithExplicitRegistry()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var registry1 = builder.AddContainerRegistry("docker-hub", "docker.io", "user1");
        var registry2 = builder.AddContainerRegistry("ghcr", "ghcr.io", "user2");

        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(registry1);

        // This project uses the explicit registry2 instead of the compose environment's default
        var project = builder.AddProject<Projects.ServiceA>("servicea")
            .WithContainerRegistry(registry2);

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // The project should use registry2 since it has an explicit WithContainerRegistry call
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("ghcr.io/user2/servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_ContainerResource_WithRegistry()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var registry = builder.AddContainerRegistry("acr", "myregistry.azurecr.io", "myrepo");
        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(registry);

        // Container resource that will be built (e.g., from a Dockerfile)
        var container = builder.AddContainer("mycontainer", "nginx");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        // The container should use the registry from the compose environment
        var containerImageReference = new ContainerImageReference(container.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("myregistry.azurecr.io/myrepo/mycontainer:latest", remoteImageName);
    }

    [Fact]
    public async Task FullRemoteImageName_WithAzureContainerRegistry_UsesRegistryEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        // Add an Azure Container Registry - should be picked up automatically as IContainerRegistry
        var acr = builder.AddAzureContainerRegistry("myacr");

        var composeEnv = builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(acr);

        var project = builder.AddProject<Projects.ServiceA>("servicea");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        acr.Resource.Outputs["loginServer"] = "myacr.azurecr.io";
        Assert.NotNull(acr.Resource.ProvisioningTaskCompletionSource);
        acr.Resource.ProvisioningTaskCompletionSource.TrySetResult();

        // With Azure Container Registry, the full image name should use the ACR login server
        var containerImageReference = new ContainerImageReference(project.Resource);
        var remoteImageName = await ((IValueProvider)containerImageReference).GetValueAsync(default);

        Assert.Equal("myacr.azurecr.io/servicea:latest", remoteImageName);
    }

    [Fact]
    public async Task PushImageToRegistry_WithLocalRegistry_OnlyTagsImage()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var fakeRuntime = new FakeContainerRuntime();

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: "push-servicea");
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());

        // No registry added - will use LocalContainerRegistry with empty endpoint
        builder.AddDockerComposeEnvironment("docker-compose");

        builder.AddProject<Projects.ServiceA>("servicea")
            .PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // Verify that TagImageAsync was called but PushImageAsync was not
        Assert.True(fakeRuntime.WasTagImageCalled, "TagImageAsync should have been called for local registry");
        Assert.False(fakeRuntime.WasPushImageCalled, "PushImageAsync should NOT have been called for local registry");

        // Verify the tag was applied correctly
        var (localName, targetName) = Assert.Single(fakeRuntime.TagImageCalls);
        Assert.StartsWith("servicea:", localName); // Local name includes a hash suffix
        Assert.StartsWith("servicea:", targetName); // Target name includes the deploy tag
    }

    [Fact]
    public async Task PushImageToRegistry_WithRemoteRegistry_PushesImage()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var fakeRuntime = new FakeContainerRuntime();

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: "push-servicea");
        builder.Services.AddSingleton<IResourceContainerImageManager>(new MockImageBuilderWithRuntime(fakeRuntime));
        builder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());

        // Add a remote registry with a non-empty endpoint
        var registry = builder.AddContainerRegistry("acr", "myregistry.azurecr.io");
        builder.AddDockerComposeEnvironment("docker-compose")
            .WithContainerRegistry(registry);

        builder.AddProject<Projects.ServiceA>("servicea")
            .PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // Verify that PushImageAsync was called (which internally tags and pushes)
        Assert.True(fakeRuntime.WasPushImageCalled, "PushImageAsync should have been called for remote registry");
    }

    private sealed class MockImageBuilderWithRuntime(IContainerRuntime runtime) : IResourceContainerImageManager
    {
        public Task BuildImageAsync(IResource resource, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task BuildImagesAsync(IEnumerable<IResource> resources, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PushImageAsync(IResource resource, CancellationToken cancellationToken)
            => runtime.PushImageAsync(resource, cancellationToken);
    }

    [Fact]
    public async Task DockerComposeUp_DependsOnPushSteps_WhenResourcesNeedToBePushed()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Diagnostics);
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);

        // Add a Docker Compose environment
        builder.AddDockerComposeEnvironment("env");

        // Add a registry
        builder.AddContainerRegistry("registry", "myregistry.azurecr.io", "myrepo");

        // Add a project resource that will need to be built and pushed
        builder.AddProject<Projects.ServiceA>("api")
            .PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // In diagnostics mode, verify the step dependencies
        var logs = mockActivityReporter.LoggedMessages
                        .Where(s => s.StepTitle == "diagnostics")
                        .Select(s => s.Message)
                        .ToList();

        outputHelper.WriteLine("Diagnostics logs:");
        foreach (var log in logs)
        {
            outputHelper.WriteLine($"  {log}");
        }

        // Verify docker-compose-up-env step exists
        Assert.Contains(logs, msg => msg.Contains("docker-compose-up-env"));

        // Verify push-api step exists
        Assert.Contains(logs, msg => msg.Contains("push-api"));

        // Verify docker-compose-up-env depends on push-api
        // The diagnostics output shows dependencies in the format: "step-name depends on: [dependencies]"
        var dockerComposeUpLines = logs.Where(l => l.Contains("docker-compose-up-env")).ToList();
        Assert.Contains(dockerComposeUpLines, msg => msg.Contains("push-api"));
    }

    [Fact]
    public async Task DockerComposeUp_DependsOnMultiplePushSteps_WhenMultipleResourcesNeedToBePushed()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Diagnostics);
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);

        // Add a Docker Compose environment
        builder.AddDockerComposeEnvironment("env");

        // Add a registry
        builder.AddContainerRegistry("registry", "myregistry.azurecr.io", "myrepo");

        // Add multiple project resources that will need to be built and pushed
        builder.AddProject<Projects.ServiceA>("api")
            .PublishAsDockerFile();

        builder.AddProject<Projects.ServiceA>("web")
            .PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // In diagnostics mode, verify the step dependencies
        var logs = mockActivityReporter.LoggedMessages
                        .Where(s => s.StepTitle == "diagnostics")
                        .Select(s => s.Message)
                        .ToList();

        outputHelper.WriteLine("Diagnostics logs:");
        foreach (var log in logs)
        {
            outputHelper.WriteLine($"  {log}");
        }

        // Verify docker-compose-up-env step exists
        Assert.Contains(logs, msg => msg.Contains("docker-compose-up-env"));

        // Verify both push steps exist
        Assert.Contains(logs, msg => msg.Contains("push-api"));
        Assert.Contains(logs, msg => msg.Contains("push-web"));

        // Verify docker-compose-up-env depends on both push steps
        var dockerComposeUpLines = logs.Where(l => l.Contains("docker-compose-up-env")).ToList();
        Assert.Contains(dockerComposeUpLines, msg => msg.Contains("push-api"));
        Assert.Contains(dockerComposeUpLines, msg => msg.Contains("push-web"));
    }

    [Fact]
    public async Task MultipleComputeEnvironmentsOnlyProcessTargetedResources()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var dockerCompose = builder.AddDockerComposeEnvironment("docker-compose");
        var kubernetes = builder.AddKubernetesEnvironment("kubernetes");

        // Container targeted to Docker Compose
        var containerForDocker = builder.AddContainer("containerdocker", "nginx")
            .WithHttpEndpoint(port: 8080, targetPort: 80, name: "http")
            .WithComputeEnvironment(dockerCompose);

        // Container targeted to Kubernetes
        var containerForK8s = builder.AddContainer("containerk8s", "nginx")
            .WithHttpEndpoint(port: 9090, targetPort: 80, name: "http")
            .WithComputeEnvironment(kubernetes);

        // Project targeted to Docker Compose
        var projectForDocker = builder.AddProject<Projects.ServiceA>("projectdocker", launchProfileName: null)
            .WithHttpEndpoint()
            .WithComputeEnvironment(dockerCompose);

        // Project targeted to Kubernetes
        var projectForK8s = builder.AddProject<Projects.ServiceA>("projectk8s", launchProfileName: null)
            .WithHttpEndpoint()
            .WithComputeEnvironment(kubernetes);

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify containerForDocker has a deployment target for Docker Compose
        var containerDockerResource = model.Resources.First(r => r.Name == "containerdocker");
        var containerDockerTarget = containerDockerResource.GetDeploymentTargetAnnotation(dockerCompose.Resource);
        Assert.NotNull(containerDockerTarget);
        Assert.Same(dockerCompose.Resource, containerDockerTarget.ComputeEnvironment);

        // Verify containerForK8s has a deployment target for Kubernetes
        var containerK8sResource = model.Resources.First(r => r.Name == "containerk8s");
        var containerK8sTarget = containerK8sResource.GetDeploymentTargetAnnotation(kubernetes.Resource);
        Assert.NotNull(containerK8sTarget);
        Assert.Same(kubernetes.Resource, containerK8sTarget.ComputeEnvironment);

        // Verify projectForDocker has a deployment target for Docker Compose
        var projectDockerResource = model.Resources.First(r => r.Name == "projectdocker");
        var projectDockerTarget = projectDockerResource.GetDeploymentTargetAnnotation(dockerCompose.Resource);
        Assert.NotNull(projectDockerTarget);
        Assert.Same(dockerCompose.Resource, projectDockerTarget.ComputeEnvironment);

        // Verify projectForK8s has a deployment target for Kubernetes
        var projectK8sResource = model.Resources.First(r => r.Name == "projectk8s");
        var projectK8sTarget = projectK8sResource.GetDeploymentTargetAnnotation(kubernetes.Resource);
        Assert.NotNull(projectK8sTarget);
        Assert.Same(kubernetes.Resource, projectK8sTarget.ComputeEnvironment);

        // Verify resources do NOT have deployment targets for other environments
        Assert.Null(containerDockerResource.GetDeploymentTargetAnnotation(kubernetes.Resource));
        Assert.Null(containerK8sResource.GetDeploymentTargetAnnotation(dockerCompose.Resource));
        Assert.Null(projectDockerResource.GetDeploymentTargetAnnotation(kubernetes.Resource));
        Assert.Null(projectK8sResource.GetDeploymentTargetAnnotation(dockerCompose.Resource));
    }

    [Fact]
    public async Task RunningTheDeploymentTargetHooksTwiceLeavesOneTargetPerEnvironment()
    {
        // The prepare-deployment-target step declares RequiredBySteps = [BeforeStart], so it runs once in
        // the BeforeStart pipeline and again in the publish DAG. Without a guard the second pass adds a
        // second DeploymentTargetAnnotation, and GetDeploymentTargetAnnotation then throws on the
        // ambiguity, which fails every publish that goes through both paths.
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var dockerCompose = builder.AddDockerComposeEnvironment("docker-compose");

        builder.AddContainer("containerdocker", "nginx")
            .WithHttpEndpoint(port: 9090, targetPort: 80, name: "http")
            .WithComputeEnvironment(dockerCompose);

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, default);
        await ExecuteBeforeStartHooksAsync(app, default);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var containerDockerResource = model.Resources.First(r => r.Name == "containerdocker");

        Assert.Single(containerDockerResource.Annotations.OfType<DeploymentTargetAnnotation>());

        var target = containerDockerResource.GetDeploymentTargetAnnotation();
        Assert.NotNull(target);
        Assert.Same(dockerCompose.Resource, target.ComputeEnvironment);

        // The surviving target must still be the configured one rather than a bare second pass.
        var service = Assert.IsType<DockerComposeServiceResource>(target.DeploymentTarget);
        Assert.Same(containerDockerResource, service.TargetResource);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    [Fact]
    public async Task DestroyCompose_WithState_RunsComposeDown()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var fakeRuntime = new FakeContainerRuntime();
        var stateManager = new InMemoryDeploymentStateManager();
        stateManager.SetSection("DockerCompose:env", new System.Text.Json.Nodes.JsonObject
        {
            ["OutputPath"] = workspace.Path,
            ["ProjectName"] = "aspire-env-test",
            ["ComposeFilePath"] = Path.Combine(workspace.Path, "docker-compose.yaml")
        });

        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Destroy);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        builder.Services.AddSingleton<IDeploymentStateManager>(stateManager);
        builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        builder.AddDockerComposeEnvironment("env");
        builder.AddProject<Projects.ServiceA>("api").PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // Verify compose down was called
        Assert.True(fakeRuntime.WasComposeDownCalled);

        // Verify destroy uses project-name-only mode (no compose file)
        // so it doesn't fail on stale build contexts in the compose file
        Assert.NotNull(fakeRuntime.LastComposeDownContext);
        Assert.Null(fakeRuntime.LastComposeDownContext.ComposeFilePath);
        Assert.Equal("aspire-env-test", fakeRuntime.LastComposeDownContext.ProjectName);

        // Verify the destroy step ran
        var createdSteps = mockActivityReporter.CreatedSteps;
        Assert.Contains(createdSteps, s => s.Contains("destroy-compose-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DestroyCompose_WithNoState_ReportsNothingToDestroy()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var fakeRuntime = new FakeContainerRuntime();
        var stateManager = new InMemoryDeploymentStateManager();
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Destroy);
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        builder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        builder.Services.AddSingleton<IDeploymentStateManager>(stateManager);
        builder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);
        builder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        builder.AddDockerComposeEnvironment("env");
        builder.AddProject<Projects.ServiceA>("api").PublishAsDockerFile();

        using var app = builder.Build();
        await app.RunAsync();

        // Verify compose down was NOT called
        Assert.False(fakeRuntime.WasComposeDownCalled);

        // Verify it reported nothing to destroy
        var completedSteps = mockActivityReporter.CompletedSteps;
        Assert.Contains(completedSteps, s => s.CompletionText.Contains("Nothing to destroy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeployThenDestroy_RoundTrip_UsesPersistedState()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var fakeRuntime = new FakeContainerRuntime();
        var stateManager = new InMemoryDeploymentStateManager();
        var mockActivityReporter = new TestPipelineActivityReporter(outputHelper);

        // Step 1: Deploy — this should persist state
        var deployBuilder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Deploy);
        deployBuilder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        deployBuilder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        deployBuilder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        deployBuilder.Services.AddSingleton<IDeploymentStateManager>(stateManager);
        deployBuilder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);

        deployBuilder.AddDockerComposeEnvironment("env");
        deployBuilder.AddProject<Projects.ServiceA>("api").PublishAsDockerFile();

        using (var deployApp = deployBuilder.Build())
        {
            await deployApp.RunAsync();
        }

        // Verify deploy persisted state
        var stateSection = await stateManager.AcquireSectionAsync("DockerCompose:env");
        Assert.NotNull(stateSection.Data["ComposeFilePath"]?.ToString());
        Assert.NotNull(stateSection.Data["ProjectName"]?.ToString());

        // Step 2: Destroy — should read the persisted state and call compose down
        fakeRuntime = new FakeContainerRuntime(); // fresh runtime to track destroy calls
        mockActivityReporter.Clear();

        var destroyBuilder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, workspace.Path, step: WellKnownPipelineSteps.Destroy);
        destroyBuilder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();
        destroyBuilder.Services.AddSingleton<IContainerRuntime>(fakeRuntime);
        destroyBuilder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        destroyBuilder.Services.AddSingleton<IDeploymentStateManager>(stateManager);
        destroyBuilder.Services.AddSingleton<IPipelineActivityReporter>(mockActivityReporter);
        destroyBuilder.Services.Configure<PipelineOptions>(o => o.SkipConfirmation = true);

        destroyBuilder.AddDockerComposeEnvironment("env");
        destroyBuilder.AddProject<Projects.ServiceA>("api").PublishAsDockerFile();

        using (var destroyApp = destroyBuilder.Build())
        {
            await destroyApp.RunAsync();
        }

        // Verify compose down was called using the state from deploy
        Assert.True(fakeRuntime.WasComposeDownCalled, "ComposeDownAsync should have been called using persisted state from deploy");
    }
}
#pragma warning restore CS0618
