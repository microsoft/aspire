// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Semver;

namespace Aspire.Cli.Npm;

/// <summary>
/// Runs npm CLI commands for package management operations.
/// </summary>
internal sealed class NpmRunner(IEnvironment environment, ITemporaryStorage temporaryStorage, ILogger<NpmRunner> logger, ProfilingTelemetry profilingTelemetry) : INpmRunner
{
    /// <summary>
    /// The canonical public npm registry URL. Commands that resolve, pack, or install
    /// packages pass this explicitly via <c>--registry</c> so resolution and install use
    /// the public feed and cannot inherit a project-level <c>.npmrc</c> that redirects to a
    /// private feed (for example an Azure DevOps Artifacts feed). Such a private feed would
    /// otherwise return 401 for packages (including transitive dependencies) it has not
    /// mirrored, breaking <c>aspire agent init</c>.
    /// See https://github.com/microsoft/aspire/issues/19370.
    /// </summary>
    private const string PublicRegistry = "https://registry.npmjs.org/";
    private const string LatestDistTag = "latest";
    private const int MaxVersionOutputLength = 4096;
    private static readonly TimeSpan s_metadataLookupTimeout = TimeSpan.FromSeconds(10);

    private readonly Lazy<string?> _npmPath = new(() => PathLookupHelper.FindFullPathFromPath("npm"));

    /// <inheritdoc />
    public bool IsAvailable => _npmPath.Value is not null;

    /// <inheritdoc />
    public async Task<SemVersion> GetLatestVersionAsync(string packageName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        cancellationToken.ThrowIfCancellationRequested();

        var npmPath = FindNpmPath();
        if (npmPath is null)
        {
            throw new InvalidOperationException("npm is not installed or not found in PATH.");
        }

        var packageSpecifier = NpmPackageInfo.FormatPackageSpecifier(packageName, LatestDistTag);
        logger.LogDebug("Resolving npm package {PackageSpecifier} using global npm configuration.", packageSpecifier);

        // `--global` applies the same registry, proxy, certificate, and authentication configuration
        // as the update command while excluding a project .npmrc. Running from an isolated directory
        // also prevents unrelated project discovery from affecting any other npm behavior.
        var tempDir = CreateIsolatedTempDirectory();

        try
        {
            var args = new[]
            {
                "view",
                packageSpecifier,
                "version",
                "--global",
                "--json=false",
                "--color=false",
                "--loglevel=error"
            };
            using var nullInput = File.OpenNullHandle();
            var startInfo = CreateNpmProcessStartInfo(npmPath, args, tempDir, environment, nullInput);
            using var activity = profilingTelemetry.StartNpmCommand(npmPath, args, tempDir);

            // The process factory forwards whole lines, which can allocate unbounded memory
            // before a callback can reject oversized output.
            var result = await ProcessCaptureRunner.RunAsync<string?>(
                startInfo,
                s_metadataLookupTimeout,
                async (process, captureCancellationToken) =>
                {
                    activity.SetProcessId(process.Id);

                    // Drain both streams concurrently so npm cannot block on a full pipe. Stderr can
                    // include configured registry details, so discard it rather than retaining it.
                    var outputTask = ReadVersionOutputAsync(process.StandardOutput, captureCancellationToken);
                    var errorTask = process.StandardError.BaseStream.CopyToAsync(
                        Stream.Null,
                        captureCancellationToken);
                    await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);

                    return await outputTask.ConfigureAwait(false);
                },
                static () => string.Empty,
                logger,
                cancellationToken);

            if (result.FailureKind is ProcessCaptureFailureKind.TimedOut)
            {
                activity.SetError($"npm timed out after {s_metadataLookupTimeout.TotalSeconds:g} seconds.");
            }
            else if (result.FailureKind is ProcessCaptureFailureKind.OutputDrainTimedOut)
            {
                activity.SetError("Timed out while reading npm output.");
            }
            else if (result.FailureKind is not null)
            {
                activity.SetError(result.FailureMessage ?? "npm could not be started.");
            }

            if (!result.Cancelled && result.FailureKind is null)
            {
                activity.SetProcessExitCode(result.ExitCode);

                if (result.ExitCode != 0)
                {
                    activity.SetError($"npm exited with code {result.ExitCode}.");
                }
                else if (result.Capture is null)
                {
                    activity.SetError($"npm output exceeded {MaxVersionOutputLength} characters.");
                }
            }

            return ResolveLatestVersionLookupResult(packageSpecifier, result, cancellationToken);
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    internal static SemVersion ResolveLatestVersionLookupResult(
        string packageSpecifier,
        ProcessCaptureResult<string?> result,
        CancellationToken cancellationToken)
    {
        if (result.FailureKind is ProcessCaptureFailureKind.TimedOut)
        {
            throw new TimeoutException(
                $"Timed out after {s_metadataLookupTimeout.TotalSeconds:g} seconds while resolving {packageSpecifier} through npm.");
        }

        if (result.FailureKind is ProcessCaptureFailureKind.OutputDrainTimedOut)
        {
            throw new TimeoutException($"Timed out while reading npm output for {packageSpecifier}.");
        }

        if (result.FailureKind is not null)
        {
            throw new InvalidOperationException(
                $"Could not run npm while resolving {packageSpecifier}: {result.FailureMessage}");
        }

        if (result.Cancelled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"npm exited with code {result.ExitCode} while resolving {packageSpecifier}.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (result.Capture is null)
        {
            throw new InvalidDataException(
                $"npm output exceeded {MaxVersionOutputLength} characters while resolving {packageSpecifier}.");
        }

        if (!SemVersion.TryParse(result.Capture.Trim(), SemVersionStyles.Strict, out var version))
        {
            throw new InvalidDataException(
                $"npm returned an invalid version while resolving {packageSpecifier}.");
        }

        return version;
    }

    internal static async Task<string?> ReadVersionOutputAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[MaxVersionOutputLength + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new string(buffer, 0, length);
            }

            length += read;
        }

        // Keep draining after the limit so npm can exit, but never accept truncated output.
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
        {
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<NpmPackageInfo?> ResolvePackageAsync(string packageName, string versionRange, CancellationToken cancellationToken)
    {
        var npmPath = FindNpmPath();
        if (npmPath is null)
        {
            return null;
        }

        logger.LogDebug("Resolving npm package {PackageSpecifier}", NpmPackageInfo.FormatPackageSpecifier(packageName, versionRange));

        // Use an isolated temp subdirectory so npm doesn't pick up .npmrc or
        // other config files from the shared temp root or the user's CWD.
        var tempDir = CreateIsolatedTempDirectory();

        try
        {
            // Resolve version: npm view <package>@<range> version
            var versionOutput = await RunNpmCommandInDirectoryAsync(
                npmPath,
                ["view", NpmPackageInfo.FormatPackageSpecifier(packageName, versionRange), "version", "--registry", PublicRegistry],
                tempDir,
                cancellationToken);

            if (versionOutput is null)
            {
                logger.LogDebug("Failed to resolve version for {PackageSpecifier}", NpmPackageInfo.FormatPackageSpecifier(packageName, versionRange));
                return null;
            }

            if (!TryExtractLastVersion(versionOutput, out var versionString))
            {
                logger.LogDebug("Could not extract version from npm output: {Output}", versionOutput.Trim());
                return null;
            }

            if (!SemVersion.TryParse(versionString, SemVersionStyles.Any, out var version))
            {
                logger.LogDebug("Could not parse npm version from output: {Output}", versionString);
                return null;
            }

            logger.LogDebug("Resolved {PackageSpecifier}", NpmPackageInfo.FormatPackageSpecifier(packageName, version));

            return new NpmPackageInfo
            {
                Version = version
            };
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    /// <inheritdoc />
    public async Task<string?> PackAsync(string packageName, string version, string outputDirectory, CancellationToken cancellationToken)
    {
        var npmPath = FindNpmPath();
        if (npmPath is null)
        {
            return null;
        }

        logger.LogDebug("Packing npm package {PackageSpecifier} to {OutputDirectory}", NpmPackageInfo.FormatPackageSpecifier(packageName, version), outputDirectory);

        var output = await RunNpmCommandInDirectoryAsync(
            npmPath,
            ["pack", NpmPackageInfo.FormatPackageSpecifier(packageName, version), "--pack-destination", outputDirectory, "--registry", PublicRegistry],
            outputDirectory,
            cancellationToken);

        if (output is null)
        {
            logger.LogDebug("Failed to pack {PackageSpecifier}", NpmPackageInfo.FormatPackageSpecifier(packageName, version));
            return null;
        }

        // npm pack outputs the filename of the created tarball
        var filename = output.Trim().Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(filename))
        {
            logger.LogDebug("npm pack returned empty filename");
            return null;
        }

        var tarballPath = Path.Combine(outputDirectory, filename);
        if (!File.Exists(tarballPath))
        {
            logger.LogDebug("npm pack output file not found: {Path}", tarballPath);
            return null;
        }

        logger.LogDebug("Packed {PackageSpecifier} to {TarballPath}", NpmPackageInfo.FormatPackageSpecifier(packageName, version), tarballPath);

        return tarballPath;
    }

    /// <inheritdoc />
    public async Task<bool> InstallGlobalAsync(string tarballPath, CancellationToken cancellationToken)
    {
        var npmPath = FindNpmPath();
        if (npmPath is null)
        {
            return false;
        }

        logger.LogDebug("Installing npm package globally from {TarballPath}", tarballPath);

        // Use an isolated temp subdirectory so npm doesn't pick up .npmrc or
        // other config files from the shared temp root or the user's CWD.
        var tempDir = CreateIsolatedTempDirectory();

        try
        {
            // The root tarball is provenance-verified, but its transitive dependencies are not.
            // Prevent dependency lifecycle scripts from executing during installation.
            var output = await RunNpmCommandInDirectoryAsync(
                npmPath,
                ["install", "-g", tarballPath, "--ignore-scripts", "--registry", PublicRegistry],
                tempDir,
                cancellationToken);

            if (output is null)
            {
                logger.LogDebug("Failed to install npm package globally from {TarballPath}", tarballPath);
                return false;
            }

            logger.LogDebug("Successfully installed npm package globally from {TarballPath}", tarballPath);
            return true;
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    private string? FindNpmPath()
    {
        var npmPath = _npmPath.Value;
        if (npmPath is null)
        {
            logger.LogDebug("npm is not installed or not found in PATH");
        }

        return npmPath;
    }

    private string CreateIsolatedTempDirectory()
    {
        return temporaryStorage.CreateTempSubdirectory("npm-").FullName;
    }

    private void CleanupTempDirectory(string tempDir)
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Failed to clean up temporary directory: {TempDir}", tempDir);
        }
    }

    /// <summary>
    /// Creates a <see cref="ProcessStartInfo"/> configured to run an npm command.
    /// On Windows, .cmd files are invoked via cmd.exe /c for reliable stdout redirection.
    /// </summary>
    /// <param name="npmPath">Path to the npm executable or batch wrapper.</param>
    /// <param name="args">npm arguments.</param>
    /// <param name="workingDirectory">Working directory for the npm process.</param>
    /// <param name="environment">Environment used to detect the host platform.</param>
    /// <param name="standardInput">
    /// Null-device handle kept alive until launch, or null when the shared process runner assigns stdin.
    /// </param>
    internal static ProcessStartInfo CreateNpmProcessStartInfo(string npmPath, string[] args, string workingDirectory, IEnvironment environment, SafeFileHandle? standardInput)
    {
        var startInfo = new ProcessStartInfo
        {
            // Give npm (and any lifecycle scripts it invokes) a null stdin so reads see EOF
            // instead of blocking on the CLI's terminal. NpmRunner is intended to be fully
            // non-interactive. See https://github.com/microsoft/aspire/issues/16791.
            StandardInputHandle = standardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };

        ProcessStartInfoHelper.SetCommand(startInfo, npmPath, args, environment.IsWindows());

        return startInfo;
    }

    /// <summary>
    /// Tries to extract the version string from npm view output. When a version range
    /// matches multiple versions, npm returns multi-line output in the format
    /// <c>@scope/pkg@version 'version'</c> per line, sorted ascending. This method
    /// returns the last (highest) version from such output, or the trimmed output
    /// when it contains a single version.
    /// </summary>
    internal static bool TryExtractLastVersion(string npmOutput, [NotNullWhen(true)] out string? version)
    {
        version = null;

        var lastLine = npmOutput
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?
            .Trim();

        if (string.IsNullOrEmpty(lastLine))
        {
            return false;
        }

        // Multi-version format: "@scope/pkg@version 'version'" — extract the quoted version.
        // Single-version format: just "version" — return as-is.
        var quoteStart = lastLine.IndexOf('\'');
        if (quoteStart >= 0)
        {
            var quoteEnd = lastLine.IndexOf('\'', quoteStart + 1);
            if (quoteEnd > quoteStart)
            {
                version = lastLine[(quoteStart + 1)..quoteEnd];
                return !string.IsNullOrEmpty(version);
            }
        }

        version = lastLine;
        return true;
    }

    private async Task<string?> RunNpmCommandInDirectoryAsync(string npmPath, string[] args, string workingDirectory, CancellationToken cancellationToken)
    {
        var argsString = string.Join(" ", args);
        logger.LogDebug("Running npm {Args} in {WorkingDirectory}", argsString, workingDirectory);

        try
        {
            using var nullInput = File.OpenNullHandle();
            var startInfo = CreateNpmProcessStartInfo(npmPath, args, workingDirectory, environment, nullInput);

            using var activity = profilingTelemetry.StartNpmCommand(npmPath, args, workingDirectory);
            var result = await Process.RunAndCaptureTextAsync(startInfo, cancellationToken).ConfigureAwait(false);
            activity.SetProcessId(result.ProcessId);
            activity.SetProcessExitCode(result.ExitStatus.ExitCode);

            if (result.ExitStatus.ExitCode != 0)
            {
                activity.SetError($"npm exited with code {result.ExitStatus.ExitCode}.");
                logger.LogDebug("npm {Args} returned non-zero exit code {ExitCode}: {Error}", argsString, result.ExitStatus.ExitCode, result.StandardError.Trim());
                return null;
            }

            return result.StandardOutput;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(ex, "Failed to run npm {Args}", argsString);
            return null;
        }
    }

}
