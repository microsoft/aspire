// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Covers legacy AddProject/AddCSharpApp behavior and compatibility contracts.
#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREEXTENSION001

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Aspire.Hosting.Ats;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Tests.Helpers;
using Aspire.Hosting.Tests.Publishing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ProjectResourceTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task AddProjectWithTrailingCommasInLaunchSettingsDoesNotThrow()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectDetails = await PrepareProjectWithTrailingCommasInLaunchSettingsAsync(workspace.WorkspaceRoot.FullName).DefaultTimeout();

        var appBuilder = CreateBuilder();

        // Should not throw - trailing commas are common in hand-edited JSON.
        appBuilder.AddProject("project", projectDetails.ProjectFilePath);

        async static Task<(string ProjectFilePath, string LaunchSettingsFilePath)> PrepareProjectWithTrailingCommasInLaunchSettingsAsync(string projectDirectoryPath)
        {
            var csProjContent = """
                                <Project Sdk="Microsoft.NET.Sdk.Web">
                                <!-- Not a real project, just a stub for testing -->
                                </Project>
                                """;

            // Note: launchSettings.json is often edited by hand; allow trailing commas.
            var launchSettingsContent = """
                                        {
                                            "profiles": {
                                                "Development": {
                                                    "commandName": "Project",
                                                    "launchBrowser": true,
                                                },
                                            },
                                        }
                                        """;

            var projectFilePath = Path.Combine(projectDirectoryPath, "Project.csproj");
            var propertiesDirectoryPath = Path.Combine(projectDirectoryPath, "Properties");
            var launchSettingsFilePath = Path.Combine(propertiesDirectoryPath, "launchSettings.json");

            await File.WriteAllTextAsync(projectFilePath, csProjContent).DefaultTimeout();

            Directory.CreateDirectory(propertiesDirectoryPath);
            await File.WriteAllTextAsync(launchSettingsFilePath, launchSettingsContent).DefaultTimeout();

            return (projectFilePath, launchSettingsFilePath);
        }
    }

    [Fact]
    public async Task AddProjectWithInvalidLaunchSettingsShouldThrowSpecificError()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectDetails = await PrepareProjectWithMalformedLaunchSettingsAsync(workspace.WorkspaceRoot.FullName).DefaultTimeout();

        var ex = Assert.Throws<DistributedApplicationException>(() =>
        {
            var appBuilder = CreateBuilder();
            appBuilder.AddProject("project", projectDetails.ProjectFilePath);
        });

        var expectedMessage = $"Failed to get effective launch profile for project resource 'project'. There is malformed JSON in the project's launch settings file at '{projectDetails.LaunchSettingsFilePath}'.";
        Assert.Equal(expectedMessage, ex.Message);

        async static Task<(string ProjectFilePath, string LaunchSettingsFilePath)> PrepareProjectWithMalformedLaunchSettingsAsync(string projectDirectoryPath)
        {
            var csProjContent = """
                                <Project Sdk="Microsoft.NET.Sdk.Web">
                                <!-- Not a real project, just a stub for testing -->
                                </Project>
                                """;

            var launchSettingsContent = """
                                        this { is } { mal formed! >
                                        """;

            var projectFilePath = Path.Combine(projectDirectoryPath, "Project.csproj");
            var propertiesDirectoryPath = Path.Combine(projectDirectoryPath, "Properties");
            var launchSettingsFilePath = Path.Combine(propertiesDirectoryPath, "launchSettings.json");

            await File.WriteAllTextAsync(projectFilePath, csProjContent).DefaultTimeout();

            Directory.CreateDirectory(propertiesDirectoryPath);
            await File.WriteAllTextAsync(launchSettingsFilePath, launchSettingsContent).DefaultTimeout();

            return (projectFilePath, launchSettingsFilePath);
        }
    }

    [Theory]
    [InlineData(KnownConfigNames.DashboardOtlpGrpcEndpointUrl)]
    [InlineData(KnownConfigNames.Legacy.DashboardOtlpGrpcEndpointUrl)]
    public async Task AddProjectAddsEnvironmentVariablesAndServiceMetadata(string dashboardOtlpGrpcEndpointUrlKey)
    {
        // Explicitly specify development environment and other config so it is constant.
        var appBuilder = CreateBuilder(args: ["--environment", "Development", $"{dashboardOtlpGrpcEndpointUrlKey}=http://localhost:18889"],
            DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProject>("projectName", launchProfileName: null);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);
        Assert.Equal("projectName", resource.Name);

        var serviceMetadata = Assert.Single(resource.Annotations.OfType<IProjectMetadata>());
        Assert.IsType<TestProject>(serviceMetadata);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Collection(config,
            env =>
            {
                Assert.Equal("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY", env.Key);
                Assert.Equal("in_memory", env.Value);
            },
            env =>
            {
                Assert.Equal("DOTNET_CLI_TELEMETRY_OPTOUT", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_DISABLE_URL_QUERY_REDACTION", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_DISABLE_URL_QUERY_REDACTION", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_EXPORTER_OTLP_ENDPOINT", env.Key);
                Assert.Equal("http://localhost:18889", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_EXPORTER_OTLP_PROTOCOL", env.Key);
                Assert.Equal("grpc", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_RESOURCE_ATTRIBUTES", env.Key);
                Assert.Equal("service.instance.id={{- index .Annotations \"otel-service-instance-id\" -}}", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_SERVICE_NAME", env.Key);
                Assert.Equal("{{- index .Annotations \"otel-service-name\" -}}", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_EXPORTER_OTLP_HEADERS", env.Key);
                var parts = env.Value.Split('=');
                Assert.Equal("x-otlp-api-key", parts[0]);
                Assert.True(Guid.TryParse(parts[1], out _));
            },
            env =>
            {
                Assert.Equal("OTEL_BLRP_SCHEDULE_DELAY", env.Key);
                Assert.Equal("1000", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_BSP_SCHEDULE_DELAY", env.Key);
                Assert.Equal("1000", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_METRIC_EXPORT_INTERVAL", env.Key);
                Assert.Equal("1000", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_TRACES_SAMPLER", env.Key);
                Assert.Equal("always_on", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_METRICS_EXEMPLAR_FILTER", env.Key);
                Assert.Equal("trace_based", env.Value);
            },
            env =>
            {
                Assert.Equal("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION", env.Key);
                Assert.Equal("true", env.Value);
            },
            env =>
            {
                Assert.Equal("LOGGING__CONSOLE__FORMATTERNAME", env.Key);
                Assert.Equal("simple", env.Value);
            });
    }

    [Theory]
    [InlineData("aspire-dashboard", false)]
    [InlineData("projectName", true)]
    public async Task AddProjectAddsOtlpExporterEnvironmentVariablesBasedOnResourceName(string resourceName, bool expectedOtlpExporter)
    {
        var appBuilder = CreateBuilder(args: ["--environment", "Development", $"{KnownConfigNames.DashboardOtlpGrpcEndpointUrl}=http://localhost:18889"],
            DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProject>(resourceName, launchProfileName: null);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var resource = Assert.Single(appModel.GetProjectResources());

        Assert.Equal(expectedOtlpExporter, resource.Annotations.OfType<OtlpExporterAnnotation>().Any());

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal(expectedOtlpExporter, config.ContainsKey(KnownOtelConfigNames.ExporterOtlpEndpoint));
    }

    [Fact]
    public async Task AddProjectWithResourceAttributesKeepsServiceInstanceId()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        // AddProject registers the OTLP exporter callback before any call made here, so this value is applied
        // after the one that carries service.instance.id. The dashboard needs that id to match the telemetry of
        // each replica to its resource.
        appBuilder.AddProject<TestProject>("api", launchProfileName: null)
            .WithReplicas(2)
            .WithEnvironment("OTEL_RESOURCE_ATTRIBUTES", "deployment.environment=dev");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var resource = Assert.Single(appModel.GetProjectResources());

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal(
            "deployment.environment=dev,service.instance.id={{- index .Annotations \"otel-service-instance-id\" -}}",
            config["OTEL_RESOURCE_ATTRIBUTES"]);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("1", false)]
    [InlineData("false", true)]
    [InlineData("0", true)]
    [InlineData(null, true)]
    public async Task AddProjectAddsEnvironmentVariablesAndServiceMetadata_OtlpAuthDisabledSetting(string? value, bool hasHeader)
    {
        var appBuilder = CreateBuilder(args: [$"{KnownConfigNames.DashboardUnsecuredAllowAnonymous}={value}"], DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProject>("projectName", launchProfileName: null);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);
        Assert.Equal("projectName", resource.Name);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        if (hasHeader)
        {
            Assert.True(config.ContainsKey("OTEL_EXPORTER_OTLP_HEADERS"), "Config should have 'OTEL_EXPORTER_OTLP_HEADERS' header and doesn't.");
        }
        else
        {
            Assert.False(config.ContainsKey("OTEL_EXPORTER_OTLP_HEADERS"), "Config shouldn't have 'OTEL_EXPORTER_OTLP_HEADERS' header and does.");
        }
    }

    [Fact]
    public void WithReplicasAddsAnnotationToProject()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProject>("projectName", launchProfileName: null)
            .WithReplicas(5);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);
        var replica = Assert.Single(resource.Annotations.OfType<ReplicaAnnotation>());

        Assert.Equal(5, replica.Replicas);
    }

    [Fact]
    public void WithLaunchProfileAddsAnnotationToProject()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: "http");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);
        Assert.Contains(resource.Annotations, a => a is LaunchProfileAnnotation);
    }

    [Fact]
    public void WithLaunchProfile_ApplicationUrlTrailingSemiColon_Ignore()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: "https");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        Assert.Collection(
            resource.Annotations.OfType<EndpointAnnotation>(),
            a =>
            {
                Assert.Equal("https", a.Name);
                Assert.Equal("https", a.UriScheme);
                Assert.Equal(7123, a.Port);
            },
            a =>
            {
                Assert.Equal("http", a.Name);
                Assert.Equal("http", a.UriScheme);
                Assert.Equal(5156, a.Port);
            });
    }

    [Fact]
    [UseDefaultXunitCulture]
    public void AddProjectFailsIfFileDoesNotExist()
    {
        var appBuilder = CreateBuilder();

        var ex = Assert.Throws<DistributedApplicationException>(() => appBuilder.AddProject<TestProject>("projectName"));
        Assert.Equal("Project file 'another-path' was not found.", ex.Message);
    }

    [Fact]
    [UseDefaultXunitCulture]
    public void SpecificLaunchProfileFailsIfProfileDoesNotExist()
    {
        var appBuilder = CreateBuilder();

        var ex = Assert.Throws<DistributedApplicationException>(() => appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: "not-exist"));
        Assert.Equal("Launch settings file does not contain 'not-exist' profile.", ex.Message);
    }

    [Fact]
    public void ExcludeLaunchProfileAddsAnnotationToProject()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: null);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        Assert.Contains(resource.Annotations, a => a is ExcludeLaunchProfileAnnotation);
    }

    [Fact]
    public async Task AspNetCoreUrlsNotInjectedInPublishMode()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Publish);

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: null)
                  .WithHttpEndpoint(port: 5000, name: "http")
                  .WithHttpsEndpoint(port: 5001, name: "https");

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Publish).DefaultTimeout();

        Assert.False(config.ContainsKey(KnownAspNetCoreConfigNames.Urls));
        Assert.False(config.ContainsKey(KnownAspNetCoreConfigNames.HttpsPort));
    }

    [Fact]
    public async Task ExcludeLaunchProfileAddsHttpOrHttpsEndpointAddsToEnv()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: null)
                  .WithHttpEndpoint(port: 5000, name: "http")
                  .WithHttpsEndpoint(port: 5001, name: "https")
                  .WithHttpEndpoint(port: 5002, name: "http2", env: "SOME_ENV")
                  .WithHttpEndpoint(port: 5003, name: "dontinjectme")
                  // Should not be included in ASPNETCORE_URLS
                  .WithEndpointsInEnvironment(filter: e => e.Name != "dontinjectme")
                  .WithEndpoint("http", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p0");
                  })
                  .WithEndpoint("https", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p1");
                  })
                  .WithEndpoint("http2", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p2");
                  })
                  .WithEndpoint("dontinjectme", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p3");
                  });

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal("http://localhost:p0;https://localhost:p1", config[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("5001", config[KnownAspNetCoreConfigNames.HttpsPort]);
        Assert.Equal("p2", config["SOME_ENV"]);
    }

    [Fact]
    public async Task ExcludeLaunchProfileAddsHttpOrHttpsEndpointAddsToEnvWithEndpointNameFilter()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: null)
                  .WithHttpEndpoint(port: 5000, name: "http")
                  .WithHttpsEndpoint(port: 5001, name: "https")
                  .WithHttpEndpoint(port: 5002, name: "http2", env: "SOME_ENV")
                  .WithHttpEndpoint(port: 5003, name: "dontinjectme")
                  .WithEndpointsInEnvironment(["http", "https", "http2"])
                  .WithEndpoint("http", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p0");
                  })
                  .WithEndpoint("https", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p1");
                  })
                  .WithEndpoint("http2", e =>
                   {
                       e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p2");
                   })
                  .WithEndpoint("dontinjectme", e =>
                   {
                       e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p3");
                   });

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal("http://localhost:p0;https://localhost:p1", config[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("5001", config[KnownAspNetCoreConfigNames.HttpsPort]);
        Assert.Equal("p2", config["SOME_ENV"]);
    }

    [Fact]
    public async Task NoEndpointsDoesNotAddAspNetCoreUrls()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<Projects.ServiceA>("projectName", launchProfileName: null);

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.False(config.ContainsKey(KnownAspNetCoreConfigNames.Urls));
        Assert.False(config.ContainsKey(KnownAspNetCoreConfigNames.HttpsPort));
    }

    [Fact]
    public async Task ProjectWithLaunchProfileAddsHttpOrHttpsEndpointAddsToEnv()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProjectWithLaunchSettings>("projectName")
                  .WithEndpoint("http", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p0");
                  });

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal("http://localhost:p0", config[KnownAspNetCoreConfigNames.Urls]);
        Assert.False(config.ContainsKey(KnownAspNetCoreConfigNames.HttpsPort));
    }

    [Fact]
    public async Task AppHostLaunchProfileSelectsTheProjectProfileWithTheSameName()
    {
        // The Aspire CLI names the AppHost's launch profile in DOTNET_LAUNCH_PROFILE, as dotnet run
        // does, so a project whose first profile is http still runs with https.
        var appBuilder = CreateBuilder(args: ["DOTNET_LAUNCH_PROFILE=https"], operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProjectWithHttpAndHttpsProfiles>("projectName")
                  .WithEndpoint("https", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p0");
                  })
                  .WithEndpoint("http", e =>
                  {
                      e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p1");
                  });

        using var app = appBuilder.Build();

        var resource = Assert.Single(app.Services.GetRequiredService<DistributedApplicationModel>().GetProjectResources());
        Assert.Equal("https", resource.GetEffectiveLaunchProfile()?.Name);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal("https://localhost:p0;http://localhost:p1", config[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("https", config["DOTNET_LAUNCH_PROFILE"]);
    }

    [Fact]
    public async Task ProjectWithMultipleLaunchProfileAppUrlsGetsAllUrls()
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        var builder = appBuilder.AddProject<TestProjectWithManyAppUrlsInLaunchSettings>("projectName");

        // Need to allocated all the endpoints we get from the launch profile applicationUrl
        var index = 0;
        foreach (var q in new[] { "http", "http2", "https", "https2", "https3" })
        {
            builder.WithEndpoint(q, e =>
            {
                e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: $"p{index++}");
            });
        }

        using var app = appBuilder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();
        var resource = Assert.Single(projectResources);
        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        Assert.Equal("https://localhost:p2;http://localhost:p0;http://localhost:p1;https://localhost:p3;https://localhost:p4", config[KnownAspNetCoreConfigNames.Urls]);

        // The first https port is the one that should be used for ASPNETCORE_HTTPS_PORT
        Assert.Equal("7144", config[KnownAspNetCoreConfigNames.HttpsPort]);
    }

    [Fact]
    public void DisabledForwardedHeadersAddsAnnotationToProject()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<Projects.ServiceA>("projectName").DisableForwardedHeaders();
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        Assert.Contains(resource.Annotations, a => a is DisableForwardedHeadersAnnotation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyManifest(bool disableForwardedHeaders)
    {
        var appBuilder = CreateBuilder();

        var project = appBuilder.AddProject<TestProjectWithLaunchSettings>("projectName");
        if (disableForwardedHeaders)
        {
            project.DisableForwardedHeaders();
        }

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var manifest = await ManifestUtils.GetManifest(resource).DefaultTimeout();

        var fordwardedHeadersEnvVar = disableForwardedHeaders
            ? ""
            : $",{Environment.NewLine}    \"ASPNETCORE_FORWARDEDHEADERS_ENABLED\": \"true\"";

        var expectedManifest = $$"""
            {
              "type": "project.v0",
              "path": "another-path",
              "env": {
                "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY": "in_memory"{{fordwardedHeadersEnvVar}},
                "HTTP_PORTS": "{projectName.bindings.http.targetPort}"
              },
              "bindings": {
                "http": {
                  "scheme": "http",
                  "protocol": "tcp",
                  "transport": "http"
                },
                "https": {
                  "scheme": "https",
                  "protocol": "tcp",
                  "transport": "http"
                }
              }
            }
            """;

        Assert.Equal(expectedManifest, manifest.ToString());
    }

    [Fact]
    public async Task VerifyManifestWithArgs()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProjectWithLaunchSettings>("projectName")
            .WithArgs("one", "two");

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var manifest = await ManifestUtils.GetManifest(resource).DefaultTimeout();

        var expectedManifest = $$"""
            {
              "type": "project.v0",
              "path": "another-path",
              "args": [
                "one",
                "two"
              ],
              "env": {
                "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY": "in_memory",
                "ASPNETCORE_FORWARDEDHEADERS_ENABLED": "true",
                "HTTP_PORTS": "{projectName.bindings.http.targetPort}"
              },
              "bindings": {
                "http": {
                  "scheme": "http",
                  "protocol": "tcp",
                  "transport": "http"
                },
                "https": {
                  "scheme": "https",
                  "protocol": "tcp",
                  "transport": "http"
                }
              }
            }
            """;

        Assert.Equal(expectedManifest, manifest.ToString());
    }

    [Fact]
    public async Task AddProjectWithArgs()
    {
        var appBuilder = DistributedApplication.CreateBuilder();

        var c1 = appBuilder.AddContainer("c1", "image2")
            .WithEndpoint("ep", e =>
            {
                e.UriScheme = "http";
                e.AllocatedEndpoint = new(e, "localhost", 1234);
            });

        var project = appBuilder.AddProject<TestProjectWithLaunchSettings>("projectName")
             .WithEndpoint("ep", e =>
             {
                 e.UriScheme = "http";
                 e.AllocatedEndpoint = new(e, "localhost", 8000);
             })
             .WithArgs(context =>
             {
                 context.Args.Add("arg1");
                 context.Args.Add(c1.GetEndpoint("ep"));
                 context.Args.Add(((IResourceWithEndpoints)context.Resource).GetEndpoint("ep"));
             });

        using var app = appBuilder.Build();

        var args = await ArgumentEvaluator.GetArgumentListAsync(project.Resource).DefaultTimeout();

        Assert.Collection(args,
            arg => Assert.Equal("arg1", arg),
            arg => Assert.Equal("http://localhost:1234", arg),
            arg => Assert.Equal("http://localhost:8000", arg));

        // We don't yet process relationships set via the callbacks
        Assert.False(project.Resource.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var relationships));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddProjectWithWildcardUrlInLaunchSettings(bool isProxied)
    {
        var appBuilder = CreateBuilder(operation: DistributedApplicationOperation.Run);

        appBuilder.AddProject<TestProjectWithWildcardUrlInLaunchSettings>("projectName")
            .WithEndpoint("http", e =>
            {
                Assert.Equal("*", e.TargetHost);
                e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p0");
                e.IsProxied = isProxied;
            })
            .WithEndpoint("https", e =>
            {
                Assert.Equal("*", e.TargetHost);
                e.AllocatedEndpoint = new(e, "localhost", e.Port!.Value, targetPortExpression: "p1");
                e.IsProxied = isProxied;
            });

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(resource, DistributedApplicationOperation.Run, TestServiceProvider.Instance).DefaultTimeout();

        var http = resource.GetEndpoint("http");
        var https = resource.GetEndpoint("https");

        if (isProxied)
        {
            // When the end point is proxied, the host should be localhost and the port should match the targetPortExpression
            Assert.Equal("http://*:p0;https://*:p1", config[KnownAspNetCoreConfigNames.Urls]);
        }
        else
        {
            Assert.Equal($"http://*:{http.TargetPort};https://*:{https.TargetPort}", config[KnownAspNetCoreConfigNames.Urls]);
        }

        Assert.Equal(https.Port.ToString(), config[KnownAspNetCoreConfigNames.HttpsPort]);
    }

    [Fact]
    public void SelectLaunchProfileName_IgnoresIISExpressProfile()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProjectWithIISExpressFirst>("projectName");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Should select the "ProjectProfile" even though "IIS Express" is first
        var selectedProfile = resource.SelectLaunchProfileName();
        Assert.Equal("ProjectProfile", selectedProfile);
    }

    [Fact]
    public void SelectLaunchProfileName_ReturnsNullWhenOnlyDisallowedProfiles()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProjectWithOnlyDisallowedProfiles>("projectName");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Should return null when no allowed profiles are found
        var selectedProfile = resource.SelectLaunchProfileName();
        Assert.Null(selectedProfile);
    }

    [Fact]
    public void SelectLaunchProfileName_SupportsExecutableCommandName()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProjectWithExecutableProfile>("projectName");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Should select the "Executable" profile, ignoring "IIS Express"
        var selectedProfile = resource.SelectLaunchProfileName();
        Assert.Equal("Executable", selectedProfile);
    }

    [Fact]
    public void SelectLaunchProfileName_AnnotationOverridesFiltering()
    {
        var appBuilder = CreateBuilder();

        // Even if we specifically request an IIS Express profile via annotation, it should work
        appBuilder.AddProject<TestProjectWithIISExpressFirst>("projectName", launchProfileName: "IIS Express");
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Annotation should override the filtering
        var selectedProfile = resource.SelectLaunchProfileName();
        Assert.Equal("IIS Express", selectedProfile);
    }

    [Fact]
    public async Task ProjectResource_AutomaticallyGeneratesBuildStep_WithCorrectDependencies()
    {
        var appBuilder = CreateBuilder();

        appBuilder.AddProject<TestProject>("test-project", launchProfileName: null);
        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Verify the project has a single PipelineStepAnnotation that emits build and push steps
        var pipelineStepAnnotation = Assert.Single(resource.Annotations.OfType<PipelineStepAnnotation>());

        var factoryContext = new PipelineStepFactoryContext
        {
            PipelineContext = null!,
            Resource = resource
        };

        var steps = (await pipelineStepAnnotation.CreateStepsAsync(factoryContext)).ToList();
        Assert.Equal(2, steps.Count);

        var buildStep = steps.First(s => s.Name == "build-test-project");
        Assert.Contains(WellKnownPipelineTags.BuildCompute, buildStep.Tags);
        Assert.Contains(WellKnownPipelineSteps.Build, buildStep.RequiredBySteps);
        Assert.Contains(WellKnownPipelineSteps.BuildPrereq, buildStep.DependsOnSteps);

        var pushStep = steps.First(s => s.Name == "push-test-project");
        Assert.Contains(WellKnownPipelineTags.PushContainerImage, pushStep.Tags);
        Assert.Contains(WellKnownPipelineSteps.Push, pushStep.RequiredBySteps);
    }

    [Fact]
    public void ProjectResourceWithContainerFilesDestinationAnnotationCreatesPipelineSteps()
    {
        var appBuilder = CreateBuilder();

        // Create a test container resource that implements IResourceWithContainerFiles
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = appBuilder.AddResource(sourceContainerResource)
            .WithImage("myimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        // Add a project and annotate it with ContainerFilesDestinationAnnotation
        appBuilder.AddProject<TestProject>("projectName", launchProfileName: null)
            .PublishWithContainerFiles(sourceContainer, "./wwwroot");

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var projectResources = appModel.GetProjectResources();

        var resource = Assert.Single(projectResources);

        // Verify the ContainerFilesDestinationAnnotation was added
        var containerFilesAnnotation = Assert.Single(resource.Annotations.OfType<ContainerFilesDestinationAnnotation>());
        Assert.Equal(sourceContainer.Resource, containerFilesAnnotation.Source);
        Assert.Equal("./wwwroot", containerFilesAnnotation.DestinationPath);

        Assert.Single(resource.Annotations.OfType<PipelineStepAnnotation>());
    }

    [Fact]
    public async Task ProjectResourceWithContainerFilesDestinationAnnotationWorks()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "build-projectName");
        builder.Services.AddSingleton<IContainerRuntime, FakeContainerRuntime>();
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: ["/app"]);
        builder.Services.AddSingleton<IProcessRunner>(processRunner);

        // Create a test container resource that implements IResourceWithContainerFiles
        var sourceContainerResource = new TestContainerFilesResource("source");
        var sourceContainer = builder.AddResource(sourceContainerResource)
            .WithImage("myimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });

        // Add a project and annotate it with ContainerFilesDestinationAnnotation
        builder.AddProject<TestProject>("projectName", launchProfileName: null)
            .PublishWithContainerFiles(sourceContainer, "./wwwroot");

        var dockerfileVerified = false;

        using var app = builder.Build();
        var fakeContainerRuntime = (FakeContainerRuntime)app.Services.GetRequiredService<IContainerRuntime>();

        fakeContainerRuntime.BuildImageAsyncCallback = async (contextPath, dockerfilePath, options, buildArgs, buildSecrets, stage, cancellationToken) =>
        {
            // Verify that the Dockerfile contains the expected COPY command
            var dockerFileContent = File.ReadAllText(dockerfilePath);
            await Verify(dockerFileContent)
                .ScrubLinesWithReplace(s => Regex.Replace(s, "FROM projectname:temp-.*", "FROM projectname:temp-"));

            dockerfileVerified = true;
        };

        await app.StartAsync();
        await app.WaitForShutdownAsync();

        Assert.Collection(
            processRunner.ProcessSpecs,
            publish => Assert.Equal("publish", publish.ArgumentList![0]),
            workingDirectory => Assert.Contains(
                "-getProperty:ContainerWorkingDirectory",
                workingDirectory.ArgumentList!));

        Assert.True(fakeContainerRuntime.WasTagImageCalled);
        var tagCall = Assert.Single(fakeContainerRuntime.TagImageCalls);
        Assert.Equal("projectname", tagCall.localImageName);
        Assert.StartsWith("projectname:temp-", tagCall.targetImageName);

        Assert.True(fakeContainerRuntime.WasBuildImageCalled);
        var buildCall = Assert.Single(fakeContainerRuntime.BuildImageCalls);
        Assert.Equal("projectname", buildCall.options?.ImageName);
        Assert.Empty(buildCall.contextPath);
        Assert.NotEmpty(buildCall.dockerfilePath);

        Assert.True(dockerfileVerified);

        Assert.True(fakeContainerRuntime.WasRemoveImageCalled);
        var removeCall = Assert.Single(fakeContainerRuntime.RemoveImageCalls);
        Assert.StartsWith("projectname:temp-", removeCall);
        Assert.Equal(tagCall.targetImageName, removeCall);
    }

    [Fact]
    public async Task ProjectResourceWithContainerFilesAndCustomImageManagerDelegatesCompleteBuild()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, step: "build-projectName");
        var containerRuntime = new FakeContainerRuntime(isRunning: false);
        builder.Services.AddSingleton<IContainerRuntime>(containerRuntime);
        builder.Services.AddSingleton<IContainerRuntimeResolver>(sp => (IContainerRuntimeResolver)sp.GetRequiredService<IContainerRuntime>());
        builder.Services.AddSingleton<IResourceContainerImageManager, MockImageBuilder>();

        var sourceContainer = builder.AddResource(new TestContainerFilesResource("source"))
            .WithImage("myimage")
            .WithAnnotation(new ContainerFilesSourceAnnotation { SourcePath = "/app/dist" });
        builder.AddProject<TestProject>("projectName", launchProfileName: null)
            .PublishWithContainerFiles(sourceContainer, "./wwwroot");

        using var app = builder.Build();
        await app.StartAsync();
        await app.WaitForShutdownAsync();

        var imageManager = (MockImageBuilder)app.Services.GetRequiredService<IResourceContainerImageManager>();
        Assert.True(imageManager.BuildImageCalled);
        Assert.Equal("projectName", Assert.Single(imageManager.BuildImageResources).Name);
        Assert.False(containerRuntime.WasHealthCheckCalled);
        Assert.False(containerRuntime.WasTagImageCalled);
        Assert.False(containerRuntime.WasBuildImageCalled);
    }

    [Fact]
    public void AddProjectGenericOverloadAddsSupportsDebuggingAnnotationInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var project = builder.AddProject<TestProject>("projectName", options => { options.ExcludeLaunchProfile = true; });

        var annotation = project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>().SingleOrDefault();
        Assert.NotNull(annotation);
        Assert.Equal("project", annotation.LaunchConfigurationType);
    }

    [Fact]
    public void AddProjectWithPathAddsSupportsDebuggingAnnotationInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var project = builder.AddProject("projectName", "another-path", options => { options.ExcludeLaunchProfile = true; });

        var annotation = project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>().SingleOrDefault();
        Assert.NotNull(annotation);
        Assert.Equal("project", annotation.LaunchConfigurationType);
    }

    [Fact]
    public void AddProjectIsObsoleteNotExperimental()
    {
        var methods = typeof(ProjectResourceBuilderExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name is nameof(ProjectResourceBuilderExtensions.AddProject)
                or nameof(ProjectResourceBuilderExtensions.AddProjectForPolyglot))
            .ToArray();

        Assert.Equal(6, methods.Count(method => method.IsPublic));
        Assert.Single(methods, method => !method.IsPublic);
        Assert.All(methods, method =>
        {
            var obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
            Assert.NotNull(obsolete);
            Assert.False(obsolete.IsError);
            Assert.Equal(
                (method.IsPublic, method.IsGenericMethodDefinition) switch
                {
                    (true, true) => "Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead. There is no generic AddDotnetProject<TProject>; pass the project path instead of the TProject type.",
                    (true, false) => "Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.",
                    _ => "Use addDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead."
                },
                obsolete.Message);
            Assert.Null(method.GetCustomAttribute<ExperimentalAttribute>());
            Assert.Equal(typeof(IResourceBuilder<ProjectResource>), method.ReturnType);
        });
    }

    [Fact]
    public void AddCSharpAppIsObsoleteNotExperimental()
    {
        var methods = typeof(ProjectResourceBuilderExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name is nameof(ProjectResourceBuilderExtensions.AddCSharpApp)
                or nameof(ProjectResourceBuilderExtensions.AddCSharpAppForPolyglot))
            .ToArray();

        Assert.Equal(3, methods.Length);
        Assert.All(methods, method =>
        {
            var obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
            Assert.NotNull(obsolete);
            Assert.False(obsolete.IsError);
            Assert.Equal(
                method.IsPublic
                    ? "Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead."
                    : "Use addDotnetProject(name, path) from the Aspire.Hosting.Dotnet package instead.",
                obsolete.Message);
            Assert.Null(method.GetCustomAttribute<ExperimentalAttribute>());
        });
    }

    [Fact]
    public void AddCSharpAppAddsSupportsDebuggingAnnotationInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var app = builder.AddCSharpApp("appName", "app-path", options => { options.ExcludeLaunchProfile = true; });

        var annotation = app.Resource.Annotations.OfType<SupportsDebuggingAnnotation>().SingleOrDefault();
        Assert.NotNull(annotation);
        Assert.Equal("project", annotation.LaunchConfigurationType);
    }

    [Theory]
    [InlineData("9.0.100", true)]
    [InlineData("10.0.100-preview.1", false)]
    [InlineData(null, false)]
    public async Task AddCSharpAppValidatesSelectedSdkVersion(string? version, bool expectFailure)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.Services.AddSingleton<IDotnetSdkVersionProvider>(
            new TestDotnetSdkVersionProvider(version));
        var appResource = builder.AddCSharpApp(
            "app",
            Path.Combine(builder.AppHostDirectory, "app.cs"),
            options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        var publishTask = builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(appResource.Resource, app.Services),
            TestContext.Current.CancellationToken);

        if (expectFailure)
        {
            var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => publishTask);
            Assert.Contains("only supported on .NET 10 or later", exception.Message);
        }
        else
        {
            await publishTask;
        }
    }

    [Fact]
    public void AddProjectCreatesRebuilderWithNameValidationPolicyAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.AddProject<TestProject>("projectName", options => { options.ExcludeLaunchProfile = true; });

        var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var rebuilder = appModel.Resources.OfType<ProjectRebuilderResource>().SingleOrDefault();
        Assert.NotNull(rebuilder);
        Assert.True(rebuilder.TryGetLastAnnotation<NameValidationPolicyAnnotation>(out var policy));
        Assert.Same(NameValidationPolicyAnnotation.None, policy);
    }

    [Fact]
    public void GetProjectMetadataThrowsWhenSeveralAnnotationsArePresent()
    {
        var resource = new ProjectResource("projectName");
        resource.Annotations.Add(new TestProject());
        resource.Annotations.Add(new OverrideTestProject());

        var exception = Assert.Throws<InvalidOperationException>(resource.GetProjectMetadata);
        Assert.Contains("projectName", exception.Message);
        Assert.Contains("more than one", exception.Message);
    }

    [Fact]
    public void GetProjectMetadataThrowsWhenTheResourceHasNoProjectMetadata()
    {
        var resource = new ProjectResource("projectName");

        var exception = Assert.Throws<InvalidOperationException>(resource.GetProjectMetadata);
        Assert.Contains("projectName", exception.Message);
        Assert.Contains(nameof(IProjectMetadata), exception.Message);
    }

    internal static IDistributedApplicationBuilder CreateBuilder(string[]? args = null, DistributedApplicationOperation operation = DistributedApplicationOperation.Publish)
    {
        var resolvedArgs = new List<string>();
        if (args != null)
        {
            resolvedArgs.AddRange(args);
        }
        if (operation == DistributedApplicationOperation.Publish)
        {
            resolvedArgs.AddRange(["--publisher", "manifest"]);
        }
        var appBuilder = DistributedApplication.CreateBuilder(resolvedArgs.ToArray());
        // Block DCP from actually starting anything up as we don't need it for this test.
        appBuilder.Services.AddKeyedSingleton<IDistributedApplicationPublisher, NoopPublisher>("manifest");

        return appBuilder;
    }

    private sealed class TestProject : IProjectMetadata
    {
        public string ProjectPath => "another-path";

        public LaunchSettings? LaunchSettings { get; set; }
    }

    private sealed class OverrideTestProject : IProjectMetadata
    {
        public string ProjectPath => "override-path";
    }

    internal abstract class BaseProjectWithProfileAndConfig : IProjectMetadata
    {
        protected Dictionary<string, LaunchProfile>? Profiles { get; set; } = new();
        protected string? JsonConfigString { get; set; }

        public string ProjectPath => "another-path";
        public LaunchSettings? LaunchSettings => new LaunchSettings { Profiles = Profiles! };
        public IConfiguration? Configuration => JsonConfigString == null ? null : new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(JsonConfigString)))
            .Build();
    }

    private sealed class TestProjectWithLaunchSettings : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithLaunchSettings()
        {
            Profiles = new()
            {
                ["http"] = new()
                {
                    CommandName = "Project",
                    CommandLineArgs = "arg1 arg2",
                    LaunchBrowser = true,
                    ApplicationUrl = "http://localhost:5031",
                    EnvironmentVariables = new()
                    {
                        [KnownAspNetCoreConfigNames.Environment] = "Development"
                    }
                }
            };
        }
    }

    private sealed class TestProjectWithHttpAndHttpsProfiles : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithHttpAndHttpsProfiles()
        {
            Profiles = new()
            {
                ["http"] = new()
                {
                    CommandName = "Project",
                    ApplicationUrl = "http://localhost:5031"
                },
                ["https"] = new()
                {
                    CommandName = "Project",
                    ApplicationUrl = "https://localhost:7031;http://localhost:5031"
                }
            };
        }
    }

    private sealed class TestProjectWithManyAppUrlsInLaunchSettings : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithManyAppUrlsInLaunchSettings()
        {
            Profiles = new()
            {
                ["https"] = new()
                {
                    CommandName = "Project",
                    CommandLineArgs = "arg1 arg2",
                    LaunchBrowser = true,
                    ApplicationUrl = "https://localhost:7144;http://localhost:5193;http://localhost:5194;https://localhost:7145;https://localhost:7146",
                    EnvironmentVariables = new()
                    {
                        [KnownAspNetCoreConfigNames.Environment] = "Development"
                    }
                }
            };
        }
    }

    private sealed class TestProjectWithWildcardUrlInLaunchSettings : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithWildcardUrlInLaunchSettings()
        {
            Profiles = new()
            {
                ["https"] = new()
                {
                    CommandName = "Project",
                    CommandLineArgs = "arg1 arg2",
                    LaunchBrowser = true,
                    ApplicationUrl = "http://*:5031;https://*:5033",
                    EnvironmentVariables = new()
                    {
                        [KnownAspNetCoreConfigNames.Environment] = "Development"
                    }
                }
            };
        }
    }

    private sealed class TestProjectWithIISExpressFirst : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithIISExpressFirst()
        {
            Profiles = new()
            {
                ["IIS Express"] = new()
                {
                    CommandName = "IISExpress",
                    LaunchBrowser = true,
                    ApplicationUrl = "http://localhost:12345"
                },
                ["ProjectProfile"] = new()
                {
                    CommandName = "Project",
                    ApplicationUrl = "http://localhost:5000"
                }
            };
        }
    }

    private sealed class TestProjectWithOnlyDisallowedProfiles : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithOnlyDisallowedProfiles()
        {
            Profiles = new()
            {
                ["IIS Express"] = new()
                {
                    CommandName = "IISExpress",
                    LaunchBrowser = true,
                    ApplicationUrl = "http://localhost:12345"
                },
                ["Docker"] = new()
                {
                    CommandName = "Docker",
                    ApplicationUrl = "http://localhost:5000"
                }
            };
        }
    }

    private sealed class TestProjectWithExecutableProfile : BaseProjectWithProfileAndConfig
    {
        public TestProjectWithExecutableProfile()
        {
            Profiles = new()
            {
                ["IIS Express"] = new()
                {
                    CommandName = "IISExpress",
                    LaunchBrowser = true,
                    ApplicationUrl = "http://localhost:12345"
                },
                ["Executable"] = new()
                {
                    CommandName = "Executable",
                    ApplicationUrl = "http://localhost:5000",
                    ExecutablePath = "dotnet",
                    CommandLineArgs = "exec app.dll"
                }
            };
        }
    }

    private sealed class TestContainerFilesResource(string name) : ContainerResource(name), IResourceWithContainerFiles
    {
    }
}