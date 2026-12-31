// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001

using System.Formats.Tar;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp.Process;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Publishing;

internal sealed partial class DockerContainerRuntime : ContainerRuntimeBase<DockerContainerRuntime>
{
    private readonly ILogger<DockerContainerRuntime> _logger;

    public DockerContainerRuntime(ILogger<DockerContainerRuntime> logger, IProcessRunner processRunner) : base(logger, processRunner)
    {
        _logger = logger;
    }

    protected override string RuntimeExecutable => KnownContainerRuntimes.Docker;
    public override string Name => "Docker";

    /// <summary>
    /// Discovers live Compose port bindings without relying on provider-specific status output.
    /// </summary>
    public override async Task<IReadOnlyList<ComposeServiceInfo>?> ComposeListServicesAsync(ComposeOperationContext context, CancellationToken cancellationToken)
    {
        await EnsureRuntimeAvailableAsync().ConfigureAwait(false);

        // Use the engine first: Compose providers can reject ps --format json or omit some bindings.
        // Compose labels identify the running containers without relying on the provider's CLI or file flags.
        // https://docs.docker.com/reference/compose-file/services/#labels
        var (listed, runningContainers) = await QueryComposeContainersAsync(
            ["ps", "--filter", $"label=com.docker.compose.project={context.ProjectName}", "--no-trunc", "--format", "{{.ID}}\t{{.Names}}"],
            context.WorkingDirectory,
            cancellationToken).ConfigureAwait(false);

        if (!listed || runningContainers.Count == 0)
        {
            return await base.ComposeListServicesAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var unresolvedContainers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in runningContainers)
        {
            // `docker ps` prints one line per container: <full ID><tab><container name>.
            // https://docs.docker.com/reference/cli/docker/container/ls/#format-the-output---format
            var separator = row.IndexOf('\t');
            if (separator <= 0 || separator == row.Length - 1)
            {
                _logger.LogDebug("Docker ps returned an invalid container record.");
                return await base.ComposeListServicesAsync(context, cancellationToken).ConfigureAwait(false);
            }

            unresolvedContainers[row[..separator]] = row[(separator + 1)..];
        }

        // Use only the fields needed for the summary; full inspect output contains environment variables.
        // https://docs.docker.com/reference/cli/docker/inspect/#list-all-port-bindings
        const string format = """{"Id":{{json .Id}},"Service":{{json (index .Config.Labels "com.docker.compose.service")}},"OneOff":{{json (index .Config.Labels "com.docker.compose.oneoff")}},"Ports":{{json .NetworkSettings.Ports}}}""";
        var inspections = new List<string>();
        // Bound argument length for large Compose projects, including on Windows.
        foreach (var batch in unresolvedContainers.Keys.Chunk(100))
        {
            // A container can disappear after ps. Inspect can still return bindings for the other IDs.
            var (_, output) = await QueryComposeContainersAsync(
                ["container", "inspect", "--format", format, "--", .. batch],
                context.WorkingDirectory,
                cancellationToken).ConfigureAwait(false);
            inspections.AddRange(output);
        }

        var results = new List<ComposeServiceInfo>();
        var resolvedServiceNames = new HashSet<string>(StringComparers.ResourceName);
        foreach (var inspection in inspections)
        {
            // Each line is one container, e.g. {"Id":"d41d8cd98f00...","Service":"web","OneOff":"False","Ports":{"80/tcp":[{"HostIp":"::","HostPort":"51324"}],"443/tcp":null}}.
            ComposeContainerInspection? container;
            try
            {
                container = JsonSerializer.Deserialize(inspection, ComposeInspectionJsonContext.Default.ComposeContainerInspection);
            }
            catch (JsonException)
            {
                _logger.LogDebug("Docker container inspect returned an invalid port binding record.");
                continue;
            }

            if (container?.Id is not { Length: > 0 } id || !unresolvedContainers.ContainsKey(id))
            {
                continue;
            }

            var oneOff = string.Equals(container.OneOff, "true", StringComparison.OrdinalIgnoreCase);
            // Null leaves the port data unknown, whereas an empty map confirms no bindings.
            if (!oneOff && (container.Service is not { Length: > 0 } || container.Ports is null))
            {
                continue;
            }

            unresolvedContainers.Remove(id);
            if (container.Service is { Length: > 0 } serviceName)
            {
                resolvedServiceNames.Add(serviceName);
            }
            if (oneOff)
            {
                continue;
            }

            var publishers = new List<ComposeServicePort>();
            foreach (var (key, bindings) in container.Ports ?? [])
            {
                var separator = key.IndexOf('/');
                if (bindings is null || separator <= 0 || separator == key.Length - 1 ||
                    !ushort.TryParse(key.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var targetPort) || targetPort == 0)
                {
                    continue;
                }

                foreach (var binding in bindings)
                {
                    if (binding?.HostPort is { } hostPortValue &&
                        ushort.TryParse(hostPortValue, NumberStyles.None, CultureInfo.InvariantCulture, out var hostPort) && hostPort > 0)
                    {
                        publishers.Add(new ComposeServicePort
                        {
                            HostAddress = binding.HostIp,
                            PublishedPort = hostPort,
                            TargetPort = targetPort,
                            Protocol = key[(separator + 1)..]
                        });
                    }
                }
            }

            results.Add(new ComposeServiceInfo { Service = container.Service, Publishers = publishers });
        }

        if (unresolvedContainers.Count == 0)
        {
            return results;
        }

        var composeServices = await base.ComposeListServicesAsync(context, cancellationToken).ConfigureAwait(false);
        if (composeServices is null)
        {
            return results.Count > 0 ? results : null;
        }

        // Older providers can omit the ID. Use the container name when available, but do not
        // guess which replica a row refers to if it has neither identifier.
        results.AddRange(composeServices.Where(service => service switch
        {
            { ContainerId: { Length: > 0 } id } => unresolvedContainers.ContainsKey(id) ||
                (id.Length >= 12 && unresolvedContainers.Keys.Any(unresolvedId => unresolvedId.StartsWith(id, StringComparison.Ordinal))),
            { ContainerName: { Length: > 0 } containerName } => unresolvedContainers.ContainsValue(containerName.TrimStart('/')),
            { Service: { Length: > 0 } serviceName } => !resolvedServiceNames.Contains(serviceName),
            _ => false
        }));

        return results;
    }

    private async Task<(bool Success, List<string> Output)> QueryComposeContainersAsync(IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = new List<string>();
        var spec = new ProcessSpec(RuntimeExecutable)
        {
            ArgumentList = arguments,
            WorkingDirectory = workingDirectory,
            ThrowOnNonZeroReturnCode = false,
            OnOutputData = line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    output.Add(line.Trim());
                }
            },
            OnErrorData = error => _logger.LogDebug("Docker endpoint discovery (stderr): {Error}", error)
        };

        var (pendingResult, processDisposable) = ProcessRunner.Run(spec);
        await using (processDisposable.ConfigureAwait(false))
        {
            var result = await pendingResult.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                _logger.LogDebug("Docker endpoint discovery ({Command}) failed with exit code {ExitCode}.", arguments[0], result.ExitCode);
            }

            return (result.ExitCode == 0, output);
        }
    }

    private async Task RunDockerBuildAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options, Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage, CancellationToken cancellationToken)
    {
        var imageName = !string.IsNullOrEmpty(options?.Tag)
            ? $"{options.ImageName}:{options.Tag}"
            : options?.ImageName ?? throw new ArgumentException("ImageName must be provided in options.", nameof(options));

        string? selectedBuilderName = null;
        string? isolatedBuilderName = null;
        var exportsArchive = !string.IsNullOrEmpty(options?.OutputPath);
        var requiresLocalImageStore = options?.RequiresLocalImageStore == true;
        var exportsLocalImageArchive = exportsArchive && requiresLocalImageStore;

        if (options?.ImageFormat == ContainerImageFormat.Oci)
        {
            if (!exportsArchive)
            {
                throw new ArgumentException("OutputPath must be provided when ImageFormat is Oci.", nameof(options));
            }
        }

        if (requiresLocalImageStore)
        {
            // Container-file layering refers to images tagged only in the active daemon's image store.
            // A Docker context name selects that context's daemon-backed Buildx builder, avoiding an
            // ambient custom builder that cannot resolve the local-only image.
            selectedBuilderName = await GetActiveDockerContextAsync(imageName, cancellationToken).ConfigureAwait(false);
        }
        else if (exportsArchive)
        {
            // Docker's in-daemon builder cannot reliably write Docker or OCI archive exporters.
            // Use an isolated BuildKit container for archive output and remove it after the build.
            // https://docs.docker.com/build/exporters/
            isolatedBuilderName = $"aspire-{Guid.NewGuid():N}";
            await CreateBuildkitInstanceAsync(isolatedBuilderName, cancellationToken).ConfigureAwait(false);
            selectedBuilderName = isolatedBuilderName;
        }

        try
        {
            var arguments = new List<string> { "buildx", "build", "--file", dockerfilePath, "--tag", imageName };

            if (!string.IsNullOrEmpty(selectedBuilderName))
            {
                arguments.AddRange(["--builder", selectedBuilderName]);
            }

            // Add platform support if specified
            if (options?.TargetPlatform is not null)
            {
                arguments.AddRange(["--platform", options.TargetPlatform.Value.ToRuntimePlatformString()]);
            }

            // Add output format support if specified
            if (!exportsLocalImageArchive &&
                (options?.ImageFormat is not null || !string.IsNullOrEmpty(options?.OutputPath)))
            {
                var outputType = options?.ImageFormat switch
                {
                    ContainerImageFormat.Oci => "type=oci",
                    ContainerImageFormat.Docker => "type=docker",
                    null => "type=docker",
                    _ => throw new ArgumentOutOfRangeException(nameof(options), options.ImageFormat, "Invalid container image format")
                };

                if (!string.IsNullOrEmpty(options?.OutputPath))
                {
                    var archivePath = ResourceExtensions.GetContainerImageArchivePath(options.OutputPath, imageName);
                    outputType += $",dest={archivePath}";
                }

                arguments.AddRange(["--output", outputType]);
            }

            // Add build arguments if specified
            arguments.AddRange(BuildArguments(buildArguments));

            // Add build secrets if specified
            arguments.AddRange(BuildSecrets(buildSecrets, useCsv: true));

            // Add stage if specified
            arguments.AddRange(BuildStage(stage));

            arguments.Add(contextPath);

            // Prepare environment variables for build secrets
            var environmentVariables = new Dictionary<string, string>();
            foreach (var buildSecret in buildSecrets)
            {
                if (buildSecret.Value.Type == BuildImageSecretType.Environment && buildSecret.Value.Value is not null)
                {
                    environmentVariables[buildSecret.Key.ToUpperInvariant()] = buildSecret.Value.Value;
                }
            }

            var processResult = await ExecuteContainerCommandWithResultAsync(
                arguments,
                "Docker build for {ImageName} failed with exit code {ExitCode}.",
                "Docker build for {ImageName} succeeded.",
                cancellationToken,
                new object[] { imageName },
                environmentVariables,
                retainOutput: true).ConfigureAwait(false);

            if (processResult.ExitCode != 0)
            {
                throw new ProcessFailedException(
                    $"Docker build failed with exit code {processResult.ExitCode}.",
                    processResult.ExitCode,
                    processResult.ProcessOutput,
                    processResult.TotalProcessOutputLineCount);
            }

            if (exportsLocalImageArchive)
            {
                await RunDockerSaveAsync(imageName, options!, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(isolatedBuilderName))
            {
                await RemoveBuildkitInstanceBestEffortAsync(isolatedBuilderName).ConfigureAwait(false);
            }
        }
    }

    public override async Task BuildImageAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options, Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage, CancellationToken cancellationToken)
    {
        if (options?.RequiresLocalImageStore == true &&
            !string.IsNullOrEmpty(options.OutputPath))
        {
            switch (options.ImageFormat)
            {
                case ContainerImageFormat.Oci:
                case ContainerImageFormat.Docker:
                case null:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(options),
                        options.ImageFormat,
                        "Invalid container image format");
            }
        }

        // Verify buildx is available before attempting a Dockerfile build
        if (!await CheckDockerBuildxAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new DistributedApplicationException(
                "Docker buildx is not available. Install the buildx plugin and try again.");
        }

        // Normalize the context path to handle trailing slashes and relative paths
        var normalizedContextPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contextPath));

        await RunDockerBuildAsync(
            normalizedContextPath,
            dockerfilePath,
            options,
            buildArguments,
            buildSecrets,
            stage,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> GetActiveDockerContextAsync(string imageName, CancellationToken cancellationToken)
    {
        var output = await ExecuteContainerCommandForOutputAsync(
            "context show",
            "context discovery",
            imageName,
            cancellationToken).ConfigureAwait(false);

        // `docker context show` emits exactly one context name, for example:
        //   desktop-linux
        var contextNames = output.Split(
            Environment.NewLine,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (contextNames is not [var contextName])
        {
            throw new DistributedApplicationException("Docker did not report exactly one active context.");
        }

        return contextName;
    }

    private async Task RunDockerSaveAsync(
        string imageName,
        ContainerImageBuildOptions options,
        CancellationToken cancellationToken)
    {
        var arguments = BuildSaveArguments(imageName, options);
        var processResult = await ExecuteContainerCommandWithResultAsync(
            arguments,
            "Docker image save for {ImageName} failed with exit code {ExitCode}.",
            "Docker image save for {ImageName} succeeded.",
            cancellationToken,
            new object[] { imageName },
            retainOutput: true).ConfigureAwait(false);

        if (processResult.ExitCode != 0)
        {
            throw new ProcessFailedException(
                $"Docker image save failed with exit code {processResult.ExitCode}.",
                processResult.ExitCode,
                processResult.ProcessOutput,
                processResult.TotalProcessOutputLineCount);
        }

        if (options.ImageFormat == ContainerImageFormat.Oci)
        {
            EnsureOciImageLayout(
                ResourceExtensions.GetContainerImageArchivePath(options.OutputPath!, imageName),
                imageName);
        }
    }

    /// <summary>
    /// Verifies that a <c>docker image save</c> archive is also an OCI image layout.
    /// </summary>
    private static void EnsureOciImageLayout(string archivePath, string imageName)
    {
        // Docker has no separate OCI save format. Docker Engine 25+ writes an OCI image layout
        // alongside the legacy Docker metadata, so the same archive serves both consumers:
        //   blobs/sha256/<digest>
        //   index.json
        //   manifest.json
        //   oci-layout
        //   repositories   (classic image store only)
        // Older engines write only manifest.json and repositories, which OCI consumers cannot read.
        // https://docs.docker.com/engine/release-notes/25.0/
        // https://github.com/opencontainers/image-spec/blob/v1.1.1/image-layout.md
        var hasLayoutFile = false;
        var hasIndex = false;
        using (var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = new TarReader(archive))
        {
            while ((!hasLayoutFile || !hasIndex) && reader.GetNextEntry(copyData: false) is { } entry)
            {
                var entryName = entry.Name;
                while (entryName.StartsWith("./", StringComparison.Ordinal))
                {
                    entryName = entryName[2..];
                }

                hasLayoutFile |= string.Equals(entryName, "oci-layout", StringComparison.Ordinal);
                hasIndex |= string.Equals(entryName, "index.json", StringComparison.Ordinal);
            }
        }

        if (!hasLayoutFile || !hasIndex)
        {
            throw new DistributedApplicationException(
                $"Docker did not write an OCI image layout when saving '{imageName}'. Exporting a ContainerImageFormat.Oci archive " +
                "for container-file layering requires Docker Engine 25 or later. Upgrade Docker, use ContainerImageFormat.Docker " +
                "for this archive, or run the publish with a container runtime that can save OCI archives, such as Podman.");
        }
    }

    /// <summary>
    /// Builds the arguments that save a locally built image as a Docker archive. Docker Engine 25+
    /// writes an archive that is also an OCI image layout.
    /// </summary>
    internal static string BuildSaveArguments(string imageName, ContainerImageBuildOptions options)
    {
        var outputPath = options.OutputPath;
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        var archivePath = ResourceExtensions.GetContainerImageArchivePath(outputPath, imageName);

        // Layered archives use a private tag whose platforms were already selected by the build.
        // Save all its variants without requiring API 1.48+ (1.52+ for multiple platforms) for filtering.
        // https://docs.docker.com/reference/cli/docker/image/save/#platform
        return $"image save --output \"{archivePath}\" \"{imageName}\"";
    }

    public override async Task<bool> CheckIfRunningAsync(CancellationToken cancellationToken)
    {
        return await CheckDockerDaemonAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> CheckDockerDaemonAsync(CancellationToken cancellationToken)
    {
        try
        {
            var exitCode = await ExecuteContainerCommandWithExitCodeAsync(
                "container ls -n 1",
                "Docker daemon is not running. Exit code: {ExitCode}.",
                "Docker daemon is running.",
                cancellationToken,
                Array.Empty<object>()).ConfigureAwait(false);

            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> CheckDockerBuildxAsync(CancellationToken cancellationToken)
    {
        try
        {
            var exitCode = await ExecuteContainerCommandWithExitCodeAsync(
                "buildx version",
                "Docker buildx version failed with exit code {ExitCode}.",
                "Docker buildx is available.",
                cancellationToken,
                Array.Empty<object>()).ConfigureAwait(false);

            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task CreateBuildkitInstanceAsync(string builderName, CancellationToken cancellationToken)
    {
        var arguments = $"buildx create --name \"{builderName}\" --driver docker-container";
        var processResult = await ExecuteContainerCommandWithResultAsync(
            arguments,
            "Failed to create buildkit instance {BuilderName} with exit code {ExitCode}.",
            "Successfully created buildkit instance {BuilderName}.",
            cancellationToken,
            new object[] { builderName },
            retainOutput: true).ConfigureAwait(false);

        if (processResult.ExitCode != 0)
        {
            throw new ProcessFailedException(
                $"Failed to create buildkit instance '{builderName}' with exit code {processResult.ExitCode}.",
                processResult.ExitCode,
                processResult.ProcessOutput,
                processResult.TotalProcessOutputLineCount);
        }
    }

    private async Task<int> RemoveBuildkitInstanceAsync(string builderName, CancellationToken cancellationToken)
    {
        var arguments = $"buildx rm \"{builderName}\"";

        return await ExecuteContainerCommandWithExitCodeAsync(
            arguments,
            "Failed to remove buildkit instance {BuilderName} with exit code {ExitCode}.",
            "Successfully removed buildkit instance {BuilderName}.",
            cancellationToken,
            new object[] { builderName }).ConfigureAwait(false);
    }

    private async Task RemoveBuildkitInstanceBestEffortAsync(string builderName)
    {
        // Cleanup must outlive a canceled publish, but it is bounded so an unresponsive Docker
        // daemon cannot delay cancellation indefinitely.
        using var cleanupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await RemoveBuildkitInstanceAsync(builderName, cleanupCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove buildkit instance {BuilderName}", builderName);
        }
    }

    private sealed record ComposeContainerInspection(string? Id, string? Service, string? OneOff, Dictionary<string, List<ComposePortBinding?>?>? Ports);

    private sealed record ComposePortBinding(string? HostIp, string? HostPort);

    [JsonSerializable(typeof(ComposeContainerInspection))]
    private sealed partial class ComposeInspectionJsonContext : JsonSerializerContext;
}
