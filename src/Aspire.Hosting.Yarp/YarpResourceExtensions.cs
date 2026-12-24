#pragma warning disable ASPIRECERTIFICATES001

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.ApplicationModel.Docker;
using Aspire.Hosting.Yarp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding YARP resources to the application model.
/// </summary>
public static class YarpResourceExtensions
{
    private const int Port = 5000;
    private const int HttpsPort = 5001;
    private const string YarpIconName = "GlobeArrowForward";
    private const string HostedYarpConfigurationPrefix = "aspire_";

    /// <summary>
    /// Adds a YARP container to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<YarpResource> AddYarp(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name)
    {
        var resource = new YarpResource(name);

        var yarpBuilder = builder.AddResource(resource)
                      .WithHttpEndpoint(name: "http", targetPort: Port)
                      .WithImage(YarpContainerImageTags.Image)
                      .WithImageRegistry(YarpContainerImageTags.Registry)
                      .WithImageTag(YarpContainerImageTags.Tag)
                      .WithIconName(YarpIconName)
                      .WithEnvironment("ASPNETCORE_ENVIRONMENT", builder.Environment.EnvironmentName)
                      .WithEntrypoint("dotnet")
                      .WithArgs("/app/yarp.dll")
                      .WithOtlpExporter()
                      .WithHttpsCertificateConfiguration(ctx =>
                      {
                          ctx.EnvironmentVariables["Kestrel__Certificates__Default__Path"] = ctx.CertificatePath;
                          ctx.EnvironmentVariables["Kestrel__Certificates__Default__KeyPath"] = ctx.KeyPath;
                          if (ctx.Password is not null)
                          {
                              ctx.EnvironmentVariables["Kestrel__Certificates__Default__Password"] = ctx.Password;
                          }

                          return Task.CompletedTask;
                      });

        if (builder.ExecutionContext.IsRunMode)
        {
            yarpBuilder.SubscribeHttpsEndpointsUpdate(ctx =>
            {
                // If a TLS certificate is configured, ensure the YARP resource has an HTTPS endpoint and
                // configure the environment variables to use it.
                yarpBuilder
                    .WithEndpoint("https", ep =>
                    {
                        // Create or update the HTTPS endpoint
                        ep.TargetPort ??= HttpsPort;
                        ep.UriScheme = "https";
                        ep.Port ??= resource.HostHttpsPort;
                    }, createIfNotExists: true)
                    .WithEnvironment("ASPNETCORE_HTTPS_PORT", resource.GetEndpoint("https").Property(EndpointProperty.Port))
                    .WithEnvironment("ASPNETCORE_URLS", $"{resource.GetEndpoint("https").Property(EndpointProperty.Scheme)}://*:{resource.GetEndpoint("https").Property(EndpointProperty.TargetPort)};{resource.GetEndpoint("http").Property(EndpointProperty.Scheme)}://*:{resource.GetEndpoint("http").Property(EndpointProperty.TargetPort)}");
            });
        }

        if (builder.ExecutionContext.IsRunMode)
        {
            yarpBuilder.WithEnvironment(ctx =>
            {
                var developerCertificateService = ctx.ExecutionContext.Services.GetRequiredService<IDeveloperCertificateService>();
                if (!developerCertificateService.SupportsContainerTrust)
                {
                    // On systems without the ASP.NET DevCert updates introduced in .NET 10, YARP will not trust the cert used
                    // by Aspire otlp endpoint when running locally. The Aspire otlp endpoint uses the dev cert, and prior to
                    // .NET 10, it was only valid for localhost, but from the container perspective, the url will be something
                    // like https://docker.host.internal, so it will NOT be valid. This is not necessary when using the latest
                    // dev cert.
                    ctx.EnvironmentVariables["YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE"] = "true";
                }
            });
        }

        yarpBuilder.WithEnvironment(ctx =>
        {
            YarpEnvConfigGenerator.PopulateEnvVariables(ctx.EnvironmentVariables, yarpBuilder.Resource.Routes, yarpBuilder.Resource.Clusters);
        });

        return yarpBuilder;
    }

    /// <summary>
    /// Configure the YARP resource.
    /// </summary>
    /// <param name="builder">The YARP resource to configure.</param>
    /// <param name="configurationBuilder">The delegate to configure YARP.</param>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<YarpResource> WithConfiguration(this IResourceBuilder<YarpResource> builder, Action<IYarpConfigurationBuilder> configurationBuilder)
    {
        var configBuilder = new YarpConfigurationBuilder(builder, builder.Resource.Routes, builder.Resource.Clusters, configurationPrefix: "");
        configurationBuilder(configBuilder);
        return builder;
    }

    /// <summary>
    /// Configures YARP for an application that hosts its own reverse proxy.
    /// </summary>
    /// <typeparam name="TResource">The resource type of the application hosting YARP.</typeparam>
    /// <param name="builder">The resource that will receive the reverse proxy configuration.</param>
    /// <param name="configurationBuilder">The delegate that configures routes and clusters.</param>
    /// <returns>The resource builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The application must load the <c>ReverseProxy</c> configuration section. For destinations
    /// that reference Aspire resources, register YARP's service discovery destination resolver.
    /// Generated route and cluster IDs use the <c>aspire_</c> prefix.
    /// <code language="csharp">
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
    /// builder.AddDotnetProject("gateway", "../Gateway/Gateway.csproj")
    ///     .WithYarp(yarp =&gt; yarp.AddRoute("/api/{**catchall}", backend));
    /// </code>
    /// </remarks>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<TResource> WithYarp<TResource>(
        this IResourceBuilder<TResource> builder,
        Action<IYarpConfigurationBuilder> configurationBuilder)
        where TResource : ExecutableResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        YarpConfigurationBuilder configBuilder;
        var annotations = builder.Resource.Annotations;
        lock (annotations)
        {
            if (!builder.Resource.TryGetLastAnnotation<HostedYarpConfigurationAnnotation>(out var configuration))
            {
                configuration = new HostedYarpConfigurationAnnotation(new YarpConfigurationBuilder(builder, [], [], HostedYarpConfigurationPrefix, annotations));
                builder.WithAnnotation(configuration).WithEnvironment(context => configuration.PopulateEnvironment(context.EnvironmentVariables));

                // A .NET project already has a language icon. Replace the default while preserving
                // a custom icon configured on the gateway.
                if (!builder.Resource.TryGetLastAnnotation<ResourceIconAnnotation>(out var icon) ||
                    (icon.IconVariant == IconVariant.Filled && icon.IconName is "CodeCsRectangle" or "CodeFsRectangle" or "CodeVbRectangle"))
                {
                    builder.WithIconName(YarpIconName);
                }
            }

            configBuilder = configuration.Builder;
        }

        // A guest callback can call WithYarp again from another thread.
        configurationBuilder(configBuilder);
        return builder;
    }

    /// <summary>
    /// Configures the host port that the YARP resource is exposed on instead of using randomly assigned port.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    [AspireExport]
    public static IResourceBuilder<YarpResource> WithHostPort(this IResourceBuilder<YarpResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint("http", endpoint =>
        {
            endpoint.Port = port;
        });
    }

    /// <summary>
    /// Configures the host HTTPS port that the YARP resource is exposed on instead of using randomly assigned port.
    /// This will only have effect if an HTTPS endpoint is configured on the YARP resource due to TLS termination being enabled.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    /// <returns>The updated resource builder.</returns>
    [AspireExport]
    public static IResourceBuilder<YarpResource> WithHostHttpsPort(this IResourceBuilder<YarpResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.HostHttpsPort = port;

        return builder.WithEndpoint("https", ep => ep.Port = port, createIfNotExists: false);
    }

    /// <summary>
    /// Enables static file serving in the YARP resource. Static files are served from the wwwroot folder.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use <see cref="WithSpaFallback"/> to serve <c>index.html</c> for unmatched navigation paths.
    /// </remarks>
    [AspireExportIgnore(Reason = "A single internal export with an optional sourcePath parameter provides the polyglot API without changing the public C# overloads.")]
    public static IResourceBuilder<YarpResource> WithStaticFiles(this IResourceBuilder<YarpResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return ConfigureStaticFiles(builder, sourcePath: null);
    }

    /// <summary>
    /// Enables static file serving. In run mode: bind mounts <paramref name="sourcePath"/> to /wwwroot.
    /// In publish mode: generates a Dockerfile whose build context is <paramref name="sourcePath"/> and
    /// copies its contents into /app/wwwroot baked into the image.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <param name="sourcePath">The source path containing static files to serve.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use <see cref="WithSpaFallback"/> to serve <c>index.html</c> for unmatched navigation paths.
    /// </remarks>
    [AspireExportIgnore(Reason = "A single internal export with an optional sourcePath parameter provides the polyglot API without changing the public C# overloads.")]
    public static IResourceBuilder<YarpResource> WithStaticFiles(this IResourceBuilder<YarpResource> builder, string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sourcePath);

        return ConfigureStaticFiles(builder, sourcePath);
    }

    /// <summary>
    /// Enables static file serving in the YARP resource.
    /// </summary>
    [AspireExport("withStaticFiles")]
    internal static IResourceBuilder<YarpResource> WithStaticFilesPolyglot(this IResourceBuilder<YarpResource> builder, string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return ConfigureStaticFiles(builder, sourcePath);
    }

    private static IResourceBuilder<YarpResource> ConfigureStaticFiles(IResourceBuilder<YarpResource> builder, string? sourcePath)
    {
        builder = builder.WithEnvironment("YARP_ENABLE_STATIC_FILES", "true");
        YarpStaticFileFallback.EnableForStaticFiles(builder);

        if (sourcePath is null)
        {
            return builder;
        }

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder.WithDockerfileFactory(sourcePath, ctx =>
            {
                var imageName = GetYarpImageName(ctx.Resource);

                return $"""
                FROM {imageName} AS yarp
                WORKDIR /app
                COPY . /app/wwwroot
                """;
            });
        }
        else
        {
            builder = builder.WithContainerFiles("/wwwroot", sourcePath);
        }

        return builder;
    }

    /// <summary>
    /// Enables or disables the Aspire-configured single-page application fallback for static files.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <param name="enabled">Whether to serve <c>index.html</c> for unmatched navigation paths. Defaults to <see langword="true"/>.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// The fallback applies to GET and HEAD requests for paths without a file extension. It uses
    /// YARP's maximum route order, so routes with a lower order take precedence. Routes with the
    /// same order are resolved using normal route precedence. Static file serving must also be
    /// enabled with <see cref="WithStaticFiles(IResourceBuilder{YarpResource})"/> or <see cref="PublishWithStaticFiles"/>.
    /// Without this method, no Aspire fallback is configured and the YARP image's defaults apply.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.AddYarp("gateway")
    ///     .WithStaticFiles("../static")
    ///     .WithSpaFallback();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<YarpResource> WithSpaFallback(this IResourceBuilder<YarpResource> builder, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        YarpStaticFileFallback.SetEnabled(builder, enabled);
        return builder;
    }

    /// <summary>
    /// In publish mode, generates a Dockerfile that copies static files from the specified resource into /app/wwwroot.
    /// </summary>
    /// <param name="builder">The resource builder for YARP.</param>
    /// <param name="resourceWithFiles">The resource with container files.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// Use <see cref="WithSpaFallback"/> to serve <c>index.html</c> for unmatched navigation paths.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<YarpResource> PublishWithStaticFiles(this IResourceBuilder<YarpResource> builder, IResourceBuilder<IResourceWithContainerFiles> resourceWithFiles)
    {
        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        // In publish mode, generate a Dockerfile that copies the container files into /app/wwwroot
        return builder
               .PublishWithContainerFiles(resourceWithFiles, "/app/wwwroot")
               .WithStaticFiles()
               .EnsurePublishWithStaticFilesDockerFileBuilder();
    }

    private static IResourceBuilder<YarpResource> EnsurePublishWithStaticFilesDockerFileBuilder(this IResourceBuilder<YarpResource> builder)
    {
        if (builder.Resource.HasAnnotationOfType<DockerfileBuilderCallbackAnnotation>())
        {
            // Dockerfile builder already configured, skip adding it again
            return builder;
        }

        return builder.WithDockerfileBuilder(".", ctx =>
        {
            var logger = ctx.Services.GetService<ILogger<YarpResource>>();
            var imageName = GetYarpImageName(ctx.Resource);

            ctx.Builder.AddContainerFilesStages(ctx.Resource, logger);

            ctx.Builder.From(imageName)
                .WorkDir("/app")
                .AddContainerFiles(ctx.Resource, "/app/wwwroot", logger);
        });
    }

    private static string GetYarpImageName(IResource resource)
    {
        if (!resource.TryGetContainerImageName(useBuiltImage: false, out var imageName) || string.IsNullOrEmpty(imageName))
        {
            imageName = $"{YarpContainerImageTags.Image}:{YarpContainerImageTags.Tag}";
        }

        return imageName;
    }

    private sealed class HostedYarpConfigurationAnnotation(YarpConfigurationBuilder builder) : IResourceAnnotation
    {
        public YarpConfigurationBuilder Builder { get; } = builder;

        public void PopulateEnvironment(Dictionary<string, object> environmentVariables)
        {
            // Resolve targets and flatten the captured configuration outside the builder lock.
            var (routes, clusters) = Builder.GetSnapshot();

            // The flattener can otherwise merge duplicate clusters with non-overlapping settings.
            var clusterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cluster in clusters)
            {
                if (!clusterIds.Add(cluster.ClusterConfig.ClusterId))
                {
                    throw new InvalidOperationException($"Duplicate YARP cluster ID '{cluster.ClusterConfig.ClusterId}'.");
                }
            }

            var generated = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            YarpEnvConfigGenerator.PopulateEnvVariables(generated, routes, clusters);

            foreach (var pair in generated)
            {
                environmentVariables[pair.Key] = pair.Value;
            }
        }
    }
}
