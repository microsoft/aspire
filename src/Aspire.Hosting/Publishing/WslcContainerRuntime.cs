// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dcp.Process;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Publishing;

internal sealed class WslcContainerRuntime : ContainerRuntimeBase<WslcContainerRuntime>
{
    public WslcContainerRuntime(ILogger<WslcContainerRuntime> logger, IProcessRunner processRunner) : base(logger, processRunner)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new DistributedApplicationException(
                "WSLc container publishing is only supported on Windows. Use Docker or Podman on this host.");
        }
    }

    protected override string RuntimeExecutable => KnownContainerRuntimes.Wslc;
    public override string Name => "WSLc";

    /// <summary>
    /// Gets the Windows host architecture, which is also the architecture of the WSLc Linux VM.
    /// </summary>
    /// <remarks>
    /// Use the OS architecture rather than the process architecture: an x64 AppHost running under emulation on
    /// ARM64 Windows still talks to an arm64 WSLc VM. Since .NET 7, <see cref="RuntimeInformation.OSArchitecture"/>
    /// reports the native architecture in emulated processes.
    /// https://learn.microsoft.com/dotnet/core/compatibility/interop/7.0/osarchitecture-emulation
    /// </remarks>
    internal Architecture HostArchitecture { get; init; } = RuntimeInformation.OSArchitecture;

    /// <summary>
    /// Determines whether a Dockerfile build can produce an image for <paramref name="platform"/>.
    /// </summary>
    /// <remarks>
    /// <c>wslc build</c> has no <c>--platform</c> option and always builds for its VM's platform. A requested
    /// platform is honored only when it is exactly that platform, in which case the build runs without a
    /// platform switch. Only linux/amd64 on x64 Windows is recognized.
    /// </remarks>
    internal bool CanBuildForPlatform(ContainerTargetPlatform? platform)
        => platform is null || (platform == ContainerTargetPlatform.LinuxAmd64 && HostArchitecture == Architecture.X64);

    public override async Task<bool> CheckIfRunningAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteContainerCommandWithExitCodeAsync(
                "container ls -n 1",
                "WSLc is not running. Exit code: {ExitCode}.",
                "WSLc is running.",
                cancellationToken,
                []).ConfigureAwait(false) == 0;
        }
        catch (Win32Exception ex)
        {
            Logger.LogDebug(ex, "Could not start WSLc. Ensure wslc.exe is installed and available on PATH.");
            return false;
        }
    }

    public override async Task BuildImageAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options, Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!CanBuildForPlatform(options?.TargetPlatform))
        {
            throw new DistributedApplicationException(
                $"WSLc cannot build Dockerfile images for '{options!.TargetPlatform!.Value.ToRuntimePlatformString()}' on this " +
                $"{HostArchitecture.ToString().ToLowerInvariant()} host. WSLc builds only for its host platform, and supports " +
                "selecting linux/amd64 only on x64 Windows. Use Docker or Podman, or set TargetPlatform to null with " +
                "WithContainerBuildOptions to build for the WSLc host platform.");
        }

        if (options?.ImageFormat is not null and not ContainerImageFormat.Docker and not ContainerImageFormat.Oci)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ImageFormat, "Invalid container image format");
        }

        if (options?.ImageName is null)
        {
            throw new ArgumentException("ImageName must be provided in options.", nameof(options));
        }

        // `wslc build` exposes --output, but its Docker driver rejects the Docker and OCI image exporters.
        // Archive output is therefore a normal tagged build followed by `wslc save`.
        var exportsArchive = !string.IsNullOrEmpty(options.OutputPath);
        if (!exportsArchive && options.ImageFormat == ContainerImageFormat.Oci)
        {
            // `wslc build` cannot choose the manifest format of an image in its local store.
            throw new ArgumentException("OutputPath must be provided when ImageFormat is Oci.", nameof(options));
        }

        if (!exportsArchive && options.Destination == ContainerImageDestination.Archive)
        {
            throw new ArgumentException("OutputPath must be provided when Destination is Archive.", nameof(options));
        }

        var imageName = !string.IsNullOrEmpty(options.Tag)
            ? $"{options.ImageName}:{options.Tag}"
            : options.ImageName;

        // `wslc build` always stores the image in WSLc's local image store, so building an archive under the
        // requested name and tag would move that tag away from any existing local image. Archive builds use an
        // invocation-private tag instead, and the requested tag is written into the saved archive's metadata.
        // Callers that set RequiresLocalImageStore already pass their own private tag and rewrite the archive.
        string? privateTag = null;
        var buildImageName = imageName;
        if (exportsArchive && !options.RequiresLocalImageStore)
        {
            privateTag = $"aspire-archive-{Guid.NewGuid():N}";
            buildImageName = $"{options.ImageName}:{privateTag}";
        }

        var normalizedContextPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contextPath));
        var arguments = new List<string> { "build", "--file", dockerfilePath, "--tag", buildImageName };
        // WSLc runs buildx inside its VM, so bare --build-arg KEY cannot inherit the host environment.
        foreach (var (key, value) in buildArguments)
        {
            if ((value ?? Environment.GetEnvironmentVariable(key)) is { } resolvedValue)
            {
                arguments.AddRange(["--build-arg", $"{key}={resolvedValue}"]);
            }
        }
        arguments.AddRange(BuildSecrets(buildSecrets, useCsv: true));
        arguments.AddRange(BuildStage(stage));
        arguments.Add(normalizedContextPath);

        var environmentVariables = new Dictionary<string, string>();
        foreach (var buildSecret in buildSecrets)
        {
            if (buildSecret.Value.Type == BuildImageSecretType.Environment && buildSecret.Value.Value is not null)
            {
                environmentVariables[buildSecret.Key.ToUpperInvariant()] = buildSecret.Value.Value;
            }
        }

        // A failed or canceled build may already have stored the private tag, so remove it on every path.
        var privateImage = privateTag is not null ? new TemporaryContainerImage(this, buildImageName, Logger) : null;
        try
        {
            var processResult = await ExecuteContainerCommandWithResultAsync(
                arguments,
                "WSLc build for {ImageName} failed with exit code {ExitCode}.",
                "WSLc build for {ImageName} succeeded.",
                cancellationToken,
                [buildImageName],
                environmentVariables,
                retainOutput: true).ConfigureAwait(false);

            if (processResult.ExitCode != 0)
            {
                throw new ProcessFailedException(
                    $"WSLc build failed with exit code {processResult.ExitCode}.",
                    processResult.ExitCode,
                    processResult.ProcessOutput,
                    processResult.TotalProcessOutputLineCount);
            }

            if (privateTag is not null)
            {
                await SavePrivateImageArchiveAsync(
                    imageName,
                    privateTag,
                    options,
                    (sourceImage, archivePath, ct) => RunWslcSaveAsync(sourceImage, options.ImageFormat, archivePath, ct),
                    cancellationToken).ConfigureAwait(false);
            }
            else if (exportsArchive)
            {
                await RunWslcSaveAsync(
                    imageName,
                    options.ImageFormat,
                    Path.GetFullPath(ResourceExtensions.GetContainerImageArchivePath(options.OutputPath!, imageName)),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (privateImage is not null)
            {
                await privateImage.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Exports an already-built image from WSLc's local image store to an archive.
    /// </summary>
    /// <example>
    /// <code>
    /// wslc save --output C:\out\myapp-latest.tar myapp:latest
    /// </code>
    /// </example>
    private async Task RunWslcSaveAsync(string imageName, ContainerImageFormat? imageFormat, string archivePath, CancellationToken cancellationToken)
    {
        // `wslc save` has no format option. Like Docker Engine 25+, it writes one archive that contains both an
        // OCI image layout (oci-layout, index.json, blobs/) and the legacy Docker metadata (manifest.json,
        // repositories), so the same archive serves ContainerImageFormat.Docker and ContainerImageFormat.Oci.
        var processResult = await ExecuteContainerCommandWithResultAsync(
            ["save", "--output", archivePath, imageName],
            "WSLc save for {ImageName} failed with exit code {ExitCode}.",
            "WSLc save for {ImageName} succeeded.",
            cancellationToken,
            [imageName],
            retainOutput: true).ConfigureAwait(false);

        if (processResult.ExitCode != 0)
        {
            throw new ProcessFailedException(
                $"WSLc save failed with exit code {processResult.ExitCode}.",
                processResult.ExitCode,
                processResult.ProcessOutput,
                processResult.TotalProcessOutputLineCount);
        }

        if (imageFormat == ContainerImageFormat.Oci && !ArchiveHasOciImageLayout(archivePath))
        {
            throw new DistributedApplicationException(
                $"WSLc did not write an OCI image layout when saving '{imageName}'. Use ContainerImageFormat.Docker " +
                "for this archive, or use Docker or Podman to write an OCI archive.");
        }
    }

    public override async Task<ContainerImageConfigInspectionResult> InspectImageConfigAsync(string imageName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageName);

        string output;
        try
        {
            output = await ExecuteContainerCommandForOutputAsync(
                ["image", "inspect", imageName, "--format", "json"],
                "inspect image config",
                imageName,
                cancellationToken).ConfigureAwait(false);
        }
        catch (DistributedApplicationException ex)
        {
            return ContainerImageConfigInspectionResult.Failure(ex.Message);
        }

        try
        {
            // `wslc image inspect --format json` returns an array, not a Go-template projection:
            // [{"Config":{"Entrypoint":null,"Cmd":["/bin/sh"],"WorkingDir":"/"}}]
            var images = JsonSerializer.Deserialize(output, WslcImageInspectionJsonContext.Default.ListWslcInspectedImage);
            if (images is [{ Config: { } config }])
            {
                return ContainerImageConfigInspectionResult.Success(
                    new ContainerImageConfig(config.Entrypoint ?? [], config.Cmd ?? [], config.WorkingDir),
                    output);
            }
        }
        catch (JsonException)
        {
            // Report malformed or unexpected metadata through the shared inspection result contract.
        }

        return ContainerImageConfigInspectionResult.Failure(
            $"WSLc returned invalid image configuration for '{imageName}'.",
            output);
    }

    public override Task<ContainerImageManifestInspectionResult> InspectImageManifestAsync(string imageName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageName);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ContainerImageManifestInspectionResult.Unsupported);
    }

    public override Task ComposeUpAsync(ComposeOperationContext context, CancellationToken cancellationToken)
        => throw CreateComposeNotSupportedException();

    public override Task ComposeDownAsync(ComposeOperationContext context, CancellationToken cancellationToken)
        => throw CreateComposeNotSupportedException();

    public override Task<IReadOnlyList<ComposeServiceInfo>?> ComposeListServicesAsync(ComposeOperationContext context, CancellationToken cancellationToken)
        => throw CreateComposeNotSupportedException();

    private static DistributedApplicationException CreateComposeNotSupportedException()
        => new("WSLc does not support Docker Compose deployment or management. Set ASPIRE_CONTAINER_RUNTIME to docker or podman for Compose operations.");
}

internal sealed class WslcInspectedImage
{
    public WslcImageConfig? Config { get; set; }
}

internal sealed class WslcImageConfig
{
    public List<string>? Entrypoint { get; set; }
    public List<string>? Cmd { get; set; }
    public string? WorkingDir { get; set; }
}

[JsonSerializable(typeof(List<WslcInspectedImage>))]
internal sealed partial class WslcImageInspectionJsonContext : JsonSerializerContext
{
}
