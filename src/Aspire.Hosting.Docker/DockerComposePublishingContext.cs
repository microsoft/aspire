// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003

using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Docker;

/// <summary>
/// Represents a context for publishing Docker Compose configurations for a distributed application.
/// </summary>
/// <remarks>
/// This context facilitates the generation of Docker Compose files using the provided application model,
/// publisher options, and execution context. It handles the allocation of ports for services and ensures
/// that the Docker Compose configuration file is created in the specified output path.
/// </remarks>
internal sealed class DockerComposePublishingContext(
    DistributedApplicationExecutionContext executionContext,
    IResourceContainerImageManager imageBuilder,
    string outputPath,
    ILogger logger,
    IReportingStep reportingStep,
    CancellationToken cancellationToken = default)
{
    private const UnixFileMode DefaultUmask = UnixFileMode.GroupExecute | UnixFileMode.GroupWrite | UnixFileMode.OtherExecute | UnixFileMode.OtherWrite;
    private const UnixFileMode MaxDefaultFilePermissions = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    public readonly IResourceContainerImageManager ImageBuilder = imageBuilder;
    public readonly string OutputPath = outputPath;

    internal async Task WriteModelAsync(DistributedApplicationModel model, DockerComposeEnvironmentResource environment)
    {
        if (!executionContext.IsPublishMode)
        {
            logger.NotInPublishingMode();
            return;
        }

        logger.StartGeneratingDockerCompose();

        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(OutputPath);

        if (model.Resources.Count == 0)
        {
            logger.EmptyModel();
            return;
        }

        await WriteDockerComposeOutputAsync(model, environment).ConfigureAwait(false);

        logger.FinishGeneratingDockerCompose(OutputPath);
    }

    private async Task WriteDockerComposeOutputAsync(DistributedApplicationModel model, DockerComposeEnvironmentResource environment)
    {
        var defaultNetwork = new Network
        {
            Name = environment.DefaultNetworkName ?? "aspire",
            Driver = "bridge",
        };

        var composeFile = new ComposeFile();
        composeFile.AddNetwork(defaultNetwork);

        IEnumerable<IResource> resources = environment.Dashboard?.Resource is IResource r
                ? [r, .. model.Resources]
                : model.Resources;

        foreach (var resource in resources)
        {
            if (resource.GetDeploymentTargetAnnotation(environment)?.DeploymentTarget is DockerComposeServiceResource serviceResource)
            {
                // Materialize Dockerfile factories for resources with DockerfileBuildAnnotation
                if (serviceResource.TargetResource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation) &&
                    dockerfileBuildAnnotation.DockerfileFactory is not null)
                {
                    var dockerfileContext = new DockerfileFactoryContext
                    {
                        Services = executionContext.Services,
                        Resource = serviceResource.TargetResource,
                        CancellationToken = cancellationToken
                    };

                    // Copy to a resource-specific path in the output folder for publishing
                    var resourceDockerfilePath = Path.Combine(OutputPath, $"{serviceResource.TargetResource.Name}.Dockerfile");
                    await dockerfileBuildAnnotation.EmitDockerfileArtifactsAsync(dockerfileContext, resourceDockerfilePath).ConfigureAwait(false);
                }

                var configuration = executionContext.Services.GetRequiredService<IConfiguration>();
                var composeService = await serviceResource.BuildComposeServiceAsync(configuration).ConfigureAwait(false);

                // Labels set with WithContainerLabel and its overloads, after suppression. They are added before the
                // PublishAsDockerComposeService customizations below run, so a customization can still change them.
                var labels = await serviceResource.TargetResource.GetContainerLabelsAsync(executionContext, logger, cancellationToken).ConfigureAwait(false);
                foreach (var (key, value) in labels)
                {
                    // Escape literal dollars without changing Compose's generated placeholders.
                    var resolved = value is string literal
                        ? literal.Replace("$", "$$", StringComparison.Ordinal)
                        : (await serviceResource.ProcessValueAsync(value, configuration).ConfigureAwait(false))?.ToString();

                    if (string.IsNullOrEmpty(resolved))
                    {
                        throw new InvalidOperationException($"Container label '{key}' on resource '{serviceResource.TargetResource.Name}' must have a non-empty value.");
                    }

                    composeService.Labels[key] = resolved;
                }

                HandleComposeFileVolumes(serviceResource, composeFile);

                composeService.Networks =
                [
                    defaultNetwork.Name,
                ];

                if (serviceResource.TargetResource.TryGetAnnotationsOfType<ContainerFileSystemCallbackAnnotation>(out var fsAnnotations))
                {
                    foreach (var a in fsAnnotations)
                    {
                        var files = await a.Callback(new() { Model = serviceResource.TargetResource, Services = executionContext.Services }, CancellationToken.None).ConfigureAwait(false);
                        foreach (var file in files)
                        {
                            HandleComposeFileConfig(composeFile, composeService, file, a.DefaultOwner, a.DefaultGroup, a.Umask ?? DefaultUmask, a.DestinationPath);
                        }
                    }
                }

                if (serviceResource.TargetResource.TryGetAnnotationsOfType<DockerComposeServiceCustomizationAnnotation>(out var annotations))
                {
                    foreach (var a in annotations)
                    {
                        a.Configure(serviceResource, composeService);
                    }
                }

                composeFile.AddService(composeService);
            }
        }

        var writeTask = await reportingStep.CreateTaskAsync(
            "Writing the Docker Compose file to the output path.",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await using (writeTask.ConfigureAwait(false))
        {
            // Call the environment's ConfigureComposeFile method to allow for custom modifications
            environment.ConfigureComposeFile?.Invoke(composeFile);

            // Allow mutation of the captured environment variables before writing
            environment.ConfigureEnvFile?.Invoke(environment.CapturedEnvironmentVariables);

            var composeOutput = composeFile.ToYaml();
            // Capture values, not the mutable model that a customization callback can retain.
            environment.PublishedDashboardLoginSettings = environment.Dashboard is { } dashboard
                ? DockerComposeServiceResource.GetDashboardLoginSettings(
                    composeFile.Services.GetValueOrDefault(dashboard.Resource.Name.ToLowerInvariant()))
                : null;
            var outputFile = Path.Combine(OutputPath, "docker-compose.yaml");
            Directory.CreateDirectory(OutputPath);
            await File.WriteAllTextAsync(outputFile, composeOutput, cancellationToken).ConfigureAwait(false);

            if (environment.CapturedEnvironmentVariables.Count > 0)
            {
                var envFilePath = Path.Combine(OutputPath, ".env");
                var envFile = EnvFile.Load(envFilePath, logger);

                foreach (var entry in environment.CapturedEnvironmentVariables)
                {
                    var envVar = entry.Value;

                    envFile.Add(entry.Key, value: null, envVar.Description, onlyIfMissing: true);
                }

                envFile.Save(includeValues: false);
            }

            await writeTask.SucceedAsync(
                $"Docker Compose file written successfully to {outputFile}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private void HandleComposeFileConfig(ComposeFile composeFile, Service composeService, ContainerFileSystemItem? item, int? uid, int? gid, UnixFileMode umask, string path)
    {
        if (item is ContainerDirectory dir)
        {
            foreach (var dirItem in dir.Entries)
            {
                HandleComposeFileConfig(composeFile, composeService, dirItem, item.Owner ?? uid, item.Group ?? gid, umask, path += "/" + item.Name);
            }

            return;
        }

        if (item is ContainerFile file)
        {
            var name = composeService.Name + "_" + path.Replace('/', '_') + "_" + file.Name;

            // If there is a source path, we should copy the file to the output path and use that instead.
            string? sourcePath = null;
            if (!string.IsNullOrEmpty(file.SourcePath))
            {
                try
                {
                    // Determine the path to copy the file to
                    sourcePath = Path.Combine(OutputPath, composeService.Name, Path.GetFileName(file.SourcePath));
                    // Files will be copied to a subdirectory named after the service
                    Directory.CreateDirectory(Path.Combine(OutputPath, composeService.Name));
                    File.Copy(file.SourcePath, sourcePath);
                    // Use a relative path for the compose file to make it portable
                    // Use unix style path separators even on Windows
                    sourcePath = Path.GetRelativePath(OutputPath, sourcePath).Replace('\\', '/');
                }
                catch
                {
                    logger.FailedToCopyFile(file.SourcePath, OutputPath);
                    throw;
                }
            }

            composeFile.AddConfig(new()
            {
                Name = name,
                File = sourcePath,
                Content = file.Contents,
            });

            composeService.AddConfig(new()
            {
                Source = name,
                Target = path + "/" + file.Name,
                Uid = (item.Owner ?? uid)?.ToString(CultureInfo.InvariantCulture),
                Gid = (item.Group ?? gid)?.ToString(CultureInfo.InvariantCulture),
                Mode = item.Mode != 0 ? item.Mode : MaxDefaultFilePermissions & ~umask,
            });

            return;
        }
    }

    private static void HandleComposeFileVolumes(DockerComposeServiceResource serviceResource, ComposeFile composeFile)
    {
        foreach (var volume in serviceResource.Volumes.Where(volume => volume.Type != "bind"))
        {
            if (composeFile.Volumes.ContainsKey(volume.Name))
            {
                continue;
            }

            var newVolume = new Volume
            {
                Name = volume.Name,
                Driver = volume.Driver ?? "local",
                External = volume.External,
            };

            composeFile.AddVolume(newVolume);
        }
    }
}
