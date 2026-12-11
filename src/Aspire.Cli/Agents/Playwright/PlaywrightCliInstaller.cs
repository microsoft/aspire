// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Security.Cryptography;
using Aspire.Cli.Agents.ClaudeCode;
using Aspire.Cli.Interaction;
using Aspire.Cli.Npm;
using Aspire.Cli.Resources;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Semver;

namespace Aspire.Cli.Agents.Playwright;

/// <summary>
/// Describes the outcome of a Playwright CLI installation attempt.
/// </summary>
internal enum PlaywrightInstallStatus
{
    /// <summary>
    /// Installation completed successfully.
    /// </summary>
    Installed,

    /// <summary>
    /// Installation completed but some post-install steps (e.g., mirroring) had warnings.
    /// </summary>
    InstalledWithWarnings,

    /// <summary>
    /// Installation was skipped because a prerequisite (npm) is not available.
    /// </summary>
    Skipped,

    /// <summary>
    /// Installation failed.
    /// </summary>
    Failed
}

/// <summary>
/// Orchestrates secure installation of the Playwright CLI with supply chain verification.
/// </summary>
internal sealed class PlaywrightCliInstaller(
    IEnumerable<IAgentClient> clients,
    INpmRunner npmRunner,
    INpmProvenanceChecker provenanceChecker,
    IPlaywrightCliRunner playwrightCliRunner,
    IInteractionService interactionService,
    IConfiguration configuration,
    ITemporaryStorage temporaryStorage,
    ILogger<PlaywrightCliInstaller> logger)
{
    /// <summary>
    /// The npm package name for the Playwright CLI.
    /// </summary>
    internal const string PackageName = "@playwright/cli";

    /// <summary>
    /// The version range to resolve. Accepts any version from 0.1.3 onwards.
    /// </summary>
    internal const string VersionRange = ">=0.1.3";

    /// <summary>
    /// The expected source repository for provenance verification.
    /// </summary>
    internal const string ExpectedSourceRepository = "https://github.com/microsoft/playwright-cli";

    /// <summary>
    /// The expected workflow file path in the source repository.
    /// </summary>
    internal const string ExpectedWorkflowPath = ".github/workflows/publish.yml";

    /// <summary>
    /// The expected SLSA build type, which identifies GitHub Actions as the CI system
    /// and implicitly confirms the OIDC token issuer is <c>https://token.actions.githubusercontent.com</c>.
    /// </summary>
    internal const string ExpectedBuildType = "https://slsa-framework.github.io/github-actions-buildtypes/workflow/v1";

    /// <summary>
    /// The name of the playwright-cli skill directory.
    /// </summary>
    internal const string PlaywrightCliSkillName = "playwright-cli";

    /// <summary>
    /// Generates skills in isolation before copying them to the selected absolute destinations.
    /// </summary>
    public async Task<(PlaywrightInstallStatus Status, string? Message, IReadOnlyList<string> InstalledSkillDirectories)> InstallSelectedAsync(IReadOnlySet<string> selectedSkillDirectories, CancellationToken cancellationToken)
    {
        // The upstream generator chooses its own output directories. Generate in isolation,
        // then copy only to destinations belonging to the selected agents and scope.
        var stagingDirectory = temporaryStorage.CreateTempSubdirectory("pwskills-");
        try
        {
            return await InstallAsync(stagingDirectory.FullName, selectedSkillDirectories, cancellationToken);
        }
        finally
        {
            try
            {
                stagingDirectory.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Failed to clean up generated Playwright skills at {Path}.", stagingDirectory.FullName);
            }
        }
    }

    /// <summary>
    /// Configuration key that disables package validation when set to "true".
    /// This is a break-glass mechanism for debugging npm service issues and must never be the default.
    /// </summary>
    internal const string DisablePackageValidationKey = "disablePlaywrightCliPackageValidation";

    /// <summary>
    /// Configuration key that overrides the version to install. When set, the specified
    /// exact version is used instead of resolving the latest from the version range.
    /// </summary>
    internal const string VersionOverrideKey = "playwrightCliVersion";

    /// <summary>
    /// Installs the Playwright CLI with supply chain verification and generates skill files.
    /// </summary>
    /// <param name="repoRoot">The workspace/repository root directory.</param>
    /// <param name="selectedSkillDirectories">The skill directories the user explicitly selected.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The installation status, optional message, and selected skill directories that were successfully written.</returns>
    public async Task<(PlaywrightInstallStatus Status, string? Message, IReadOnlyList<string> InstalledSkillDirectories)> InstallAsync(string repoRoot, IReadOnlySet<string> selectedSkillDirectories, CancellationToken cancellationToken)
    {
        return await interactionService.ShowStatusAsync(
            AgentCommandStrings.PlaywrightCliInstaller_InstallingStatus,
            () => InstallCoreAsync(repoRoot, selectedSkillDirectories, cancellationToken));
    }

    private async Task<(PlaywrightInstallStatus Status, string? Message, IReadOnlyList<string> InstalledSkillDirectories)> InstallCoreAsync(string repoRoot, IReadOnlySet<string> selectedSkillDirectories, CancellationToken cancellationToken)
    {
        // Early exit if npm is not available — playwright-cli requires npm.
        if (!npmRunner.IsAvailable)
        {
            logger.LogDebug("npm is not available on PATH, skipping Playwright CLI installation.");
            return (PlaywrightInstallStatus.Skipped, null, []);
        }

        // Step 1: Resolve the target version from the public npm registry.
        var versionOverride = configuration[VersionOverrideKey];
        string effectiveRange;

        if (!string.IsNullOrEmpty(versionOverride))
        {
            // The override is forwarded directly to npm as an exact version specifier, so reject
            // anything that is not a strict SemVer 2.0 version (e.g. ranges like ">=1.0.0", npm
            // dist-tags like "latest", or arbitrary strings). This prevents a malformed config
            // value from being interpreted by npm in unexpected ways and gives the user a clear
            // error rather than a generic resolve failure.
            // See https://semver.org/spec/v2.0.0.html for the accepted shape.
            if (!SemVersion.TryParse(versionOverride, SemVersionStyles.Strict, out _))
            {
                return (PlaywrightInstallStatus.Failed, string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.PlaywrightCliInstaller_InvalidVersionOverride, VersionOverrideKey, versionOverride), []);
            }

            effectiveRange = versionOverride;
            logger.LogDebug("Using version override from '{ConfigKey}': {Version}", VersionOverrideKey, versionOverride);
        }
        else
        {
            effectiveRange = VersionRange;
        }

        logger.LogDebug("Resolving {Package}@{Range} from the public npm registry.", PackageName, effectiveRange);
        var packageInfo = await npmRunner.ResolvePackageAsync(PackageName, effectiveRange, cancellationToken);

        if (packageInfo is null)
        {
            return (PlaywrightInstallStatus.Failed, string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.PlaywrightCliInstaller_FailedToResolvePackage, NpmPackageInfo.FormatPackageSpecifier(PackageName, effectiveRange)), []);
        }

        logger.LogDebug("Resolved {PackageSpecifier}.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version));

        // Step 2: Check if a suitable version is already installed.
        var installedVersion = await playwrightCliRunner.GetVersionAsync(cancellationToken);
        if (installedVersion is not null)
        {
            var comparison = SemVersion.ComparePrecedence(installedVersion, packageInfo.Version);
            if (comparison >= 0)
            {
                logger.LogDebug(
                    "playwright-cli {InstalledVersion} is already installed (target: {TargetVersion}), skipping installation.",
                    installedVersion,
                    packageInfo.Version);

                // Still install skills in case they're missing.
                return await InstallAndMirrorSkillsAsync(repoRoot, selectedSkillDirectories, cancellationToken);
            }

            logger.LogDebug(
                "Upgrading playwright-cli from {InstalledVersion} to {TargetVersion}.",
                installedVersion,
                packageInfo.Version);
        }

        // Check break-glass configuration to bypass package validation.
        var validationDisabled = string.Equals(configuration[DisablePackageValidationKey], "true", StringComparison.OrdinalIgnoreCase);
        if (validationDisabled)
        {
            logger.LogWarning(
                "Package validation is disabled via '{ConfigKey}'. " +
                "Sigstore attestation, provenance, and integrity checks will be skipped. " +
                "This should only be used for debugging npm service issues.",
                DisablePackageValidationKey);
        }

        // Step 3: Download the tarball via npm pack.
        var tempDir = temporaryStorage.CreateTempSubdirectory("pw-").FullName;

        try
        {
            logger.LogDebug("Downloading {PackageSpecifier} to {TempDir}.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version), tempDir);
            var tarballPath = await npmRunner.PackAsync(PackageName, packageInfo.Version.ToString(), tempDir, cancellationToken);

            if (tarballPath is null)
            {
                logger.LogWarning("Failed to download {PackageSpecifier}.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version));
                return (PlaywrightInstallStatus.Failed, string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.PlaywrightCliInstaller_FailedToDownload, NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version)), []);
            }

            if (!validationDisabled)
            {
                // Step 4: Verify provenance via Sigstore bundle verification and SLSA attestation checks.
                // The digest is computed from the downloaded archive so verification binds the
                // exact package bytes to the signed provenance statement.
                var tarballIntegrity = ComputeIntegrity(tarballPath);
                logger.LogDebug("Verifying provenance for {PackageSpecifier}.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version));
                var provenanceResult = await provenanceChecker.VerifyProvenanceAsync(
                    PackageName,
                    packageInfo.Version.ToString(),
                    ExpectedSourceRepository,
                    ExpectedWorkflowPath,
                    ExpectedBuildType,
                    refInfo => string.Equals(refInfo.Kind, "tags", StringComparison.Ordinal) &&
                               (string.Equals(refInfo.Name, $"{packageInfo.Version}", StringComparison.Ordinal) ||
                                string.Equals(refInfo.Name, $"v{packageInfo.Version}", StringComparison.Ordinal)),
                    tarballIntegrity,
                    cancellationToken);

                if (!provenanceResult.IsVerified)
                {
                    logger.LogWarning(
                        "Provenance verification failed for {PackageSpecifier}: {Outcome}. Expected source repository: {ExpectedRepo}",
                        NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version),
                        provenanceResult.Outcome,
                        ExpectedSourceRepository);
                    return (PlaywrightInstallStatus.Failed, string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.PlaywrightCliInstaller_ProvenanceVerificationFailed, NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version), provenanceResult.Outcome), []);
                }

                logger.LogDebug(
                    "Provenance verification passed for {PackageSpecifier} (source: {SourceRepo})",
                    NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version),
                    provenanceResult.Provenance?.SourceRepository);
            }

            // Step 5: Install globally from the verified tarball.
            logger.LogDebug("Installing {PackageSpecifier} globally.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version));
            var installSuccess = await npmRunner.InstallGlobalAsync(tarballPath, cancellationToken);

            if (!installSuccess)
            {
                logger.LogWarning("Failed to install {PackageSpecifier} globally.", NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version));
                return (PlaywrightInstallStatus.Failed, string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.PlaywrightCliInstaller_FailedToInstallGlobally, NpmPackageInfo.FormatPackageSpecifier(PackageName, packageInfo.Version)), []);
            }

            // Step 6: Generate skill files and mirror to selected locations.
            return await InstallAndMirrorSkillsAsync(repoRoot, selectedSkillDirectories, cancellationToken);
        }
        finally
        {
            // Clean up temporary directory.
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Failed to clean up temporary directory: {TempDir}", tempDir);
            }
        }
    }

    /// <summary>
    /// Runs <c>playwright-cli install --skills</c>, then mirrors the generated files
    /// to the user-selected locations and cleans up any unselected locations that
    /// playwright-cli created during this run.
    /// </summary>
    private async Task<(PlaywrightInstallStatus Status, string? Message, IReadOnlyList<string> InstalledSkillDirectories)> InstallAndMirrorSkillsAsync(
        string repoRoot,
        IReadOnlySet<string> selectedSkillDirectories,
        CancellationToken cancellationToken)
    {
        logger.LogDebug("Generating Playwright CLI skill files.");
        var preExisting = SnapshotPlaywrightSkillDirs(repoRoot);
        var skillsInstalled = await playwrightCliRunner.InstallSkillsAsync(repoRoot, cancellationToken);
        if (!skillsInstalled)
        {
            return (PlaywrightInstallStatus.Failed, AgentCommandStrings.PlaywrightCliInstaller_FailedToGenerateSkillFiles, []);
        }

        return MirrorSkillFiles(repoRoot, selectedSkillDirectories, preExisting);
    }

    /// <summary>
    /// Snapshots which playwright-cli skill directories already exist across all
    /// known skill locations so we can tell what was created during this run.
    /// </summary>
    private HashSet<string> SnapshotPlaywrightSkillDirs(string repoRoot)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skillBaseDirectory in GetGeneratedSkillBaseDirectories(repoRoot))
        {
            var dir = Path.Combine(repoRoot, skillBaseDirectory, PlaywrightCliSkillName);
            if (Directory.Exists(dir))
            {
                existing.Add(skillBaseDirectory);
            }
        }
        return existing;
    }

    private IEnumerable<string> GetGeneratedSkillBaseDirectories(string repoRoot)
    {
        var workspaceRoot = new DirectoryInfo(repoRoot);

        return
        [
            .. clients.Select(client => Path.GetRelativePath(repoRoot,
                client.GetSkillBaseDirectory(AgentConfigurationScope.Project, workspaceRoot)))
                .Distinct(StringComparer.OrdinalIgnoreCase),
            // Legacy output from the upstream generator; never offered as installation destinations.
            Path.Combine(".github", "skills"),
            Path.Combine(".opencode", "skill")
        ];
    }

    /// <summary>
    /// Mirrors the playwright-cli skill directory from the primary location to all
    /// user-selected skill directories, then cleans up any directories that
    /// playwright-cli created in unselected locations during this run.
    /// </summary>
    private (PlaywrightInstallStatus Status, string? Message, IReadOnlyList<string> InstalledSkillDirectories) MirrorSkillFiles(string repoRoot, IReadOnlySet<string> selectedSkillDirectories, HashSet<string> preExistingLocations)
    {
        // Playwright emits Claude-format skills even when another client is selected.
        // https://github.com/microsoft/playwright-cli/issues/294
        var primarySkillBaseDirectory = Path.GetRelativePath(repoRoot, clients.Single(client => string.Equals(client.Id, ClaudeCodeAgentClient.ClientId, StringComparisons.AgentClientId))
            .GetSkillBaseDirectory(AgentConfigurationScope.Project, new DirectoryInfo(repoRoot)));
        var primarySkillDir = Path.Combine(repoRoot, primarySkillBaseDirectory, PlaywrightCliSkillName);

        if (!Directory.Exists(primarySkillDir))
        {
            logger.LogWarning("Primary skill directory does not exist: {PrimarySkillDir}", primarySkillDir);
            return (PlaywrightInstallStatus.Failed, AgentCommandStrings.PlaywrightCliInstaller_FailedToGenerateSkillFiles, []);
        }

        var installedSkillDirectories = new List<string>();
        // Mirror to each user-selected location (skip the primary — it's the source).
        foreach (var skillBaseDir in selectedSkillDirectories)
        {
            if (string.Equals(skillBaseDir, primarySkillBaseDirectory, StringComparison.OrdinalIgnoreCase))
            {
                installedSkillDirectories.Add(skillBaseDir);
                continue;
            }

            var targetSkillDir = Path.Combine(repoRoot, skillBaseDir, PlaywrightCliSkillName);

            try
            {
                SyncDirectory(primarySkillDir, targetSkillDir);
                installedSkillDirectories.Add(skillBaseDir);
                logger.LogDebug("Mirrored playwright-cli skills to {TargetDir}.", targetSkillDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Failed to mirror playwright-cli skills to {TargetDir}.", targetSkillDir);
            }
        }

        // Clean up playwright-cli directories that were created during this run
        // in locations the user didn't select. We only remove directories that
        // didn't exist before install — pre-existing content is never touched.
        foreach (var skillBaseDirectory in GetGeneratedSkillBaseDirectories(repoRoot))
        {
            if (selectedSkillDirectories.Contains(skillBaseDirectory))
            {
                continue; // User selected this location — keep it
            }

            if (preExistingLocations.Contains(skillBaseDirectory))
            {
                continue; // Was already there before this run — leave it alone
            }

            var skillDir = Path.Combine(repoRoot, skillBaseDirectory, PlaywrightCliSkillName);
            if (!Directory.Exists(skillDir))
            {
                continue;
            }

            try
            {
                Directory.Delete(skillDir, recursive: true);
                logger.LogDebug("Removed playwright-cli skills from unselected location: {SkillDir}", skillDir);

                RemoveEmptyParentDirectories(skillDir, repoRoot, skillBaseDirectory, logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Failed to remove playwright-cli skills from {SkillDir}.", skillDir);
            }
        }

        if (installedSkillDirectories.Count == selectedSkillDirectories.Count)
        {
            return (PlaywrightInstallStatus.Installed, null, installedSkillDirectories);
        }

        return installedSkillDirectories.Count == 0
            ? (PlaywrightInstallStatus.Failed, AgentCommandStrings.PlaywrightCliInstaller_FailedToMirrorSkillFiles, installedSkillDirectories)
            : (PlaywrightInstallStatus.InstalledWithWarnings, AgentCommandStrings.PlaywrightCliInstaller_InstalledWithMirrorWarnings, installedSkillDirectories);
    }

    /// <summary>
    /// Walks up from <paramref name="startDir"/> and removes empty parent directories,
    /// stopping at <paramref name="stopDir"/> (never deleted). The number of levels walked
    /// is bounded by the segment count in <paramref name="relativeSkillDirectory"/> + 1
    /// as an additional safeguard against unintended recursion.
    /// </summary>
    internal static void RemoveEmptyParentDirectories(string startDir, string stopDir, string relativeSkillDirectory, ILogger? logger = null)
    {
        var maxDepth = relativeSkillDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
        var depth = 0;
        var parent = Path.GetDirectoryName(startDir);
        while (parent is not null
            && ++depth <= maxDepth
            && !string.Equals(parent, stopDir, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(parent)
            && Directory.GetFileSystemEntries(parent).Length == 0)
        {
            Directory.Delete(parent);
            logger?.LogDebug("Removed empty directory: {Dir}", parent);
            parent = Path.GetDirectoryName(parent);
        }
    }

    /// <summary>
    /// Synchronizes the contents of the source directory to the target directory,
    /// creating, updating, and removing files so the target matches the source exactly.
    /// </summary>
    internal static void SyncDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        if (IsLink(targetDir, File.GetAttributes(targetDir)))
        {
            throw new IOException("Cannot synchronize a skill into a linked directory.");
        }

        // Remove links themselves before copying or cleaning up, never their targets.
        var directories = new Stack<string>();
        directories.Push(targetDir);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in Directory.GetFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if (IsLink(entry, attributes))
                {
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        Directory.Delete(entry);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
                else if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories.Push(entry);
                }
            }
        }

        // Copy regular files without following links in the generated source skill.
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var sourceFile in Directory.GetFiles(sourceDir, "*", enumerationOptions))
        {
            var relativePath = Path.GetRelativePath(sourceDir, sourceFile);
            var targetFile = Path.Combine(targetDir, relativePath);

            var targetFileDir = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(targetFileDir))
            {
                Directory.CreateDirectory(targetFileDir);
            }

            File.Copy(sourceFile, targetFile, overwrite: true);
        }

        // Links were removed above, so any reparse points left in the target are non-link entries
        // such as OneDrive placeholders. Enumerate them so stale placeholder files are cleaned up too.
        var targetCleanupOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };

        // Remove files in target that don't exist in source
        if (Directory.Exists(targetDir))
        {
            foreach (var targetFile in Directory.GetFiles(targetDir, "*", targetCleanupOptions))
            {
                var relativePath = Path.GetRelativePath(targetDir, targetFile);
                var sourceFile = Path.Combine(sourceDir, relativePath);

                if (!File.Exists(sourceFile))
                {
                    File.Delete(targetFile);
                }
            }

            // Remove empty directories in target
            foreach (var dir in Directory.GetDirectories(targetDir, "*", targetCleanupOptions)
                .OrderByDescending(d => d.Length))
            {
                if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                {
                    Directory.Delete(dir);
                }
            }
        }
    }

    // ReparsePoint alone also marks non-link entries such as OneDrive/cloud-files placeholders,
    // so only symbolic links and junctions (which report a LinkTarget) are treated as links.
    private static bool IsLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget is not null;
    }

    /// <summary>
    /// Computes the SHA-512 SRI integrity value for a file.
    /// </summary>
    internal static string ComputeIntegrity(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return $"sha512-{Convert.ToBase64String(SHA512.HashData(stream))}";
    }

}
