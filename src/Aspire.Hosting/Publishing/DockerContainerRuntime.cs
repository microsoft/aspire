// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001

using System.Formats.Tar;
using System.Globalization;
using System.Net;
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
        var runningContainers = await ListComposeContainersAsync(context, cancellationToken).ConfigureAwait(false);
        if (runningContainers is null or { Count: 0 })
        {
            return await base.ComposeListServicesAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var unresolvedContainers = runningContainers.Where(entry => !entry.Value.OneOff)
            .ToDictionary(StringComparer.Ordinal);

        // Use only the fields needed for the summary; full inspect output contains environment variables.
        // https://docs.docker.com/reference/cli/docker/inspect/#list-all-port-bindings
        const string format = """{"Id":{{json .Id}},"Ports":{{json .NetworkSettings.Ports}}}""";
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

        var inspectedServices = new Dictionary<string, ComposeServiceInfo>(StringComparer.Ordinal);
        foreach (var inspection in inspections)
        {
            // Each line is one container, e.g. {"Id":"d41d8cd98f00...","Ports":{"80/tcp":[{"HostIp":"::","HostPort":"51324"}],"443/tcp":null}}.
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

            // Null leaves the port data unknown, whereas an empty map confirms no bindings.
            if (container is not { Id: { Length: > 0 } id, Ports: { } ports } || !unresolvedContainers.TryGetValue(id, out var running))
            {
                continue;
            }

            var publishers = new List<ComposeServicePort>();
            var complete = true;
            foreach (var (key, bindings) in ports)
            {
                if (bindings is null or { Count: 0 })
                {
                    continue;
                }

                var separator = key.IndexOf('/');
                if (separator <= 0 || separator == key.Length - 1 ||
                    !ushort.TryParse(key.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var targetPort) || targetPort == 0)
                {
                    complete = false;
                    continue;
                }

                foreach (var binding in bindings)
                {
                    if (binding is { HostIp: { Length: > 0 }, HostPort: { } hostPortValue } &&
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
                    else
                    {
                        complete = false;
                    }
                }
            }

            if (complete)
            {
                unresolvedContainers.Remove(id);
            }
            else
            {
                _logger.LogDebug("Docker container inspect returned incomplete port bindings for {ContainerId}.", id);
            }

            if (complete || publishers.Count > 0)
            {
                inspectedServices[id] = new ComposeServiceInfo { Service = running.Service, Publishers = publishers };
            }
        }

        if (unresolvedContainers.Count == 0)
        {
            return [.. inspectedServices.Values];
        }

        var composeServices = await base.ComposeListServicesAsync(context, cancellationToken).ConfigureAwait(false);
        // Containers may change during inspection or Compose status. Reconcile with a fresh list
        // before matching status rows, including one-offs that were not in the original list.
        var refreshed = await ListComposeContainersAsync(context, cancellationToken).ConfigureAwait(false);
        var results = new List<ComposeServiceInfo>();
        if (refreshed is null)
        {
            results.AddRange(inspectedServices.Values);
        }
        else
        {
            var previouslyUnresolved = unresolvedContainers;
            unresolvedContainers = new(StringComparer.Ordinal);
            foreach (var (id, container) in refreshed)
            {
                if (container.OneOff)
                {
                    continue;
                }

                if (inspectedServices.TryGetValue(id, out var inspected) && !previouslyUnresolved.ContainsKey(id))
                {
                    results.Add(inspected);
                }
                else if (ParseListedPorts(container.ListedPorts) is { Count: > 0 } publishers)
                {
                    results.Add(new ComposeServiceInfo { Service = container.Service, Publishers = publishers });
                }
                else
                {
                    unresolvedContainers[id] = container;
                    if (inspected is not null)
                    {
                        results.Add(inspected);
                    }
                }
            }
        }

        if (unresolvedContainers.Count == 0)
        {
            return results;
        }

        if (composeServices is null)
        {
            return results.Count > 0 ? results : null;
        }

        var anonymousServices = new List<ComposeServiceInfo>();
        foreach (var service in composeServices)
        {
            var id = service switch
            {
                { ContainerId: { Length: > 0 } containerId } => unresolvedContainers.ContainsKey(containerId) ? containerId :
                    containerId.Length >= 12 ? unresolvedContainers.Keys.FirstOrDefault(candidate => candidate.StartsWith(containerId, StringComparison.Ordinal)) : null,
                { ContainerName: { Length: > 0 } name } => unresolvedContainers.FirstOrDefault(candidate => candidate.Value.Name == name.TrimStart('/')).Key,
                _ => null
            };
            if (id is not null && unresolvedContainers.Remove(id, out var container))
            {
                if (inspectedServices.TryGetValue(id, out var partial))
                {
                    var additional = service.Publishers?.Where(publisher => !partial.Publishers!.Any(binding =>
                        MatchesPublishedBinding(publisher, binding, allowMissingFields: false))).ToList();
                    if (additional is { Count: > 0 })
                    {
                        results.Add(new ComposeServiceInfo { Service = container.Service, Publishers = additional });
                    }
                }
                else
                {
                    results.Add(new ComposeServiceInfo { Service = container.Service, Publishers = service.Publishers });
                }
            }
            else if (string.IsNullOrEmpty(service.ContainerId) && string.IsNullOrEmpty(service.ContainerName))
            {
                anonymousServices.Add(service);
            }
        }

        if (refreshed is null)
        {
            return results;
        }

        // Compose status may have observed a one-off that exited before the second listing.
        var oneOffBindings = refreshed.Values.Concat(runningContainers.Where(entry => !refreshed.ContainsKey(entry.Key)).Select(entry => entry.Value))
            .Where(container => container.OneOff).ToLookup(
            container => container.Service, container => ParseListedPorts(container.ListedPorts), StringComparers.ResourceName);
        var unresolvedServiceNames = unresolvedContainers.Values.Select(container => container.Service).ToHashSet(StringComparers.ResourceName);
        foreach (var service in anonymousServices)
        {
            if (service.Service is not { Length: > 0 } serviceName || !unresolvedServiceNames.Contains(serviceName))
            {
                continue;
            }

            // An anonymous row can also repeat a binding that was already inspected or merged by ID.
            var publishers = service.Publishers?.Where(publisher => !results.Any(result =>
                StringComparers.ResourceName.Equals(result.Service, serviceName) &&
                result.Publishers?.Any(binding => MatchesPublishedBinding(publisher, binding, allowMissingFields: false)) == true) &&
                !oneOffBindings[serviceName].Any(bindings => bindings is null ||
                    bindings.Any(binding => MatchesPublishedBinding(publisher, binding, allowMissingFields: true)))).ToList();
            if (publishers is { Count: > 0 })
            {
                results.Add(new ComposeServiceInfo { Service = serviceName, Publishers = publishers });
            }
        }

        return results;
    }

    private async Task<Dictionary<string, RunningComposeContainer>?> ListComposeContainersAsync(ComposeOperationContext context, CancellationToken cancellationToken)
    {
        var (success, rows) = await QueryComposeContainersAsync(
            ["ps", "--filter", $"label=com.docker.compose.project={context.ProjectName}", "--no-trunc", "--format",
                "{{.ID}}\t{{.Names}}\t{{.Label \"com.docker.compose.service\"}}\t{{.Label \"com.docker.compose.oneoff\"}}\t{{.Ports}}"],
            context.WorkingDirectory,
            cancellationToken).ConfigureAwait(false);
        if (!success)
        {
            return null;
        }

        var containers = new Dictionary<string, RunningComposeContainer>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            // `docker ps` prints <full ID><tab><name><tab><service><tab><one-off flag><tab><ports>.
            // Missing labels and ports are empty fields, including a possible trailing tab.
            // https://docs.docker.com/reference/cli/docker/container/ls/#format-the-output---format
            if (row.Split('\t') is not [{ Length: > 0 } id, { Length: > 0 } name, var service, var oneOff, var listedPorts])
            {
                _logger.LogDebug("Docker ps returned an invalid container record.");
                return null;
            }

            if (service.Length > 0)
            {
                containers[id] = new RunningComposeContainer(name, service, string.Equals(oneOff, "true", StringComparison.OrdinalIgnoreCase), listedPorts);
            }
        }

        return containers;
    }

    private List<ComposeServicePort>? ParseListedPorts(string listedPorts)
    {
        if (string.IsNullOrWhiteSpace(listedPorts))
        {
            return [];
        }

        // `docker ps` can group ports into ranges: `0.0.0.0:8080-8081->80-81/tcp, [::]:8080->80/tcp, 443/tcp`.
        // Entries without `->` are exposed but not published.
        // https://docs.docker.com/reference/cli/docker/container/ls/
        var publishers = new List<ComposeServicePort>();
        foreach (var range in listedPorts.AsSpan().Split(','))
        {
            var entry = listedPorts.AsSpan()[range].Trim();
            var arrow = entry.IndexOf("->", StringComparison.Ordinal);
            var slash = entry.LastIndexOf('/');
            if (arrow < 0)
            {
                if (slash > 0 && slash < entry.Length - 1 && TryParsePortRange(entry[..slash], out _, out _))
                {
                    continue;
                }

                _logger.LogDebug("Docker ps returned an invalid exposed port record.");
                return null;
            }

            var colon = entry[..arrow].LastIndexOf(':');
            if (colon <= 0 || slash <= arrow + 2 || slash == entry.Length - 1 ||
                !IPAddress.TryParse(entry[..colon].Trim('[').Trim(']'), out var hostAddress) ||
                !TryParsePortRange(entry[(colon + 1)..arrow], out var hostStart, out var hostEnd) ||
                !TryParsePortRange(entry[(arrow + 2)..slash], out var targetStart, out var targetEnd) ||
                hostEnd - hostStart != targetEnd - targetStart)
            {
                _logger.LogDebug("Docker ps returned an invalid published port binding.");
                return null;
            }

            var host = hostAddress.ToString();
            var protocol = entry[(slash + 1)..].ToString();
            for (var offset = 0; offset <= hostEnd - hostStart; offset++)
            {
                publishers.Add(new ComposeServicePort
                {
                    HostAddress = host,
                    PublishedPort = hostStart + offset,
                    TargetPort = targetStart + offset,
                    Protocol = protocol
                });
            }
        }

        return publishers;

        static bool TryParsePortRange(ReadOnlySpan<char> text, out ushort start, out ushort end)
        {
            var dash = text.IndexOf('-');
            end = 0;
            if (!ushort.TryParse(dash < 0 ? text : text[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out start) || start == 0)
            {
                return false;
            }

            if (dash < 0)
            {
                end = start;
                return true;
            }

            return ushort.TryParse(text[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out end) && end >= start;
        }
    }

    // Missing status fields cannot prove a duplicate, but may leave a possible one-off match.
    private static bool MatchesPublishedBinding(ComposeServicePort status, ComposeServicePort inspected, bool allowMissingFields)
    {
        return status.PublishedPort == inspected.PublishedPort &&
            (status.TargetPort == inspected.TargetPort || allowMissingFields && status.TargetPort is null) &&
            (string.Equals(status.Protocol, inspected.Protocol, StringComparison.OrdinalIgnoreCase) || allowMissingFields && string.IsNullOrEmpty(status.Protocol)) &&
            (string.Equals(status.HostAddress, inspected.HostAddress, StringComparison.Ordinal) ||
                allowMissingFields && (string.IsNullOrEmpty(status.HostAddress) || string.IsNullOrEmpty(inspected.HostAddress)) ||
                (IPAddress.TryParse(status.HostAddress, out var statusIp) &&
                    IPAddress.TryParse(inspected.HostAddress, out var inspectedIp) && statusIp.Equals(inspectedIp)));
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
                    output.Add(line);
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

    private sealed record ComposeContainerInspection(string? Id, Dictionary<string, List<ComposePortBinding?>?>? Ports);

    private sealed record RunningComposeContainer(string Name, string Service, bool OneOff, string ListedPorts);

    private sealed record ComposePortBinding(string? HostIp, string? HostPort);

    [JsonSerializable(typeof(ComposeContainerInspection))]
    private sealed partial class ComposeInspectionJsonContext : JsonSerializerContext;
}
