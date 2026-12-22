// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Agents.Playwright;
using Aspire.Cli.Npm;
using Semver;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// A fake implementation of <see cref="INpmRunner"/> for testing.
/// </summary>
internal sealed class FakeNpmRunner : INpmRunner
{
    public bool IsAvailable { get; set; } = true;

    public SemVersion LatestVersion { get; set; } = new(0, 0, 0);

    public Exception? LatestVersionFailure { get; set; }

    public Func<string, CancellationToken, Task<SemVersion>>? GetLatestVersionAsyncCallback { get; set; }

    public Func<string, string, CancellationToken, Task<NpmPackageInfo?>>? ResolvePackageAsyncCallback { get; set; }

    public Task<SemVersion> GetLatestVersionAsync(string packageName, CancellationToken cancellationToken)
    {
        if (GetLatestVersionAsyncCallback is not null)
        {
            return GetLatestVersionAsyncCallback(packageName, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        return LatestVersionFailure is null
            ? Task.FromResult(LatestVersion)
            : Task.FromException<SemVersion>(LatestVersionFailure);
    }

    public Task<NpmPackageInfo?> ResolvePackageAsync(string packageName, string versionRange, CancellationToken cancellationToken)
        => ResolvePackageAsyncCallback?.Invoke(packageName, versionRange, cancellationToken) ?? Task.FromResult<NpmPackageInfo?>(null);

    public Task<string?> PackAsync(string packageName, string version, string outputDirectory, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

    public Task<bool> InstallGlobalAsync(string tarballPath, CancellationToken cancellationToken)
        => Task.FromResult(true);
}

/// <summary>
/// A fake implementation of <see cref="INpmProvenanceChecker"/> for testing.
/// </summary>
internal sealed class FakeNpmProvenanceChecker : INpmProvenanceChecker
{
    public Task<ProvenanceVerificationResult> VerifyProvenanceAsync(string packageName, string version, string expectedSourceRepository, string expectedWorkflowPath, string expectedBuildType, Func<WorkflowRefInfo, bool>? validateWorkflowRef, string? sriIntegrity, CancellationToken cancellationToken)
        => Task.FromResult(new ProvenanceVerificationResult
        {
            Outcome = ProvenanceVerificationOutcome.Verified,
            Provenance = new NpmProvenanceData { SourceRepository = expectedSourceRepository }
        });
}

/// <summary>
/// A fake implementation of <see cref="IPlaywrightCliRunner"/> for testing.
/// </summary>
internal sealed class FakePlaywrightCliRunner : IPlaywrightCliRunner
{
    internal static string SkillBaseDirectory { get; } = Path.Combine(".claude", "skills");

    public SemVersion? InstalledVersion { get; set; }

    public Task<SemVersion?> GetVersionAsync(CancellationToken cancellationToken)
        => Task.FromResult(InstalledVersion);

    public Task<bool> InstallSkillsAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var skillDirectory = Path.Combine(workingDirectory, SkillBaseDirectory, PlaywrightCliInstaller.PlaywrightCliSkillName);
        Directory.CreateDirectory(skillDirectory);
        File.WriteAllText(Path.Combine(skillDirectory, "SKILL.md"), "# Playwright CLI Skill");

        return Task.FromResult(true);
    }
}
