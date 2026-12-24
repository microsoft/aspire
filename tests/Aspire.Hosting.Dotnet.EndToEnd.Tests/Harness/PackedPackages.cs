// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using Aspire.Shared.DotnetWatch;
using Aspire.Tests.Utils;
using Xunit;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// The packages that the repository packed, which the scenarios consume: the folder named by <c>BUILT_NUGETS_PATH</c> (set
/// by CI), otherwise this checkout's <c>artifacts/packages/&lt;configuration&gt;/Shipping</c> folder.
/// </summary>
internal sealed class PackedPackages
{
    public const string BuiltNuGetsPathVariable = "BUILT_NUGETS_PATH";

    public const string DotnetPackageId = "Aspire.Hosting.Dotnet";

    // The .NET watch payloads are packed only with this property (off by default, so official packages leave them out).
    // build.cmd forwards only /p: properties to MSBuild, and build.sh takes both forms.
    private const string PackInstructions =
        "Pack with /p:IncludeDotnetWatchPayloads=true, for example: ./build.sh -pack /p:IncludeDotnetWatchPayloads=true " +
        "(.\\build.cmd on Windows). On CI, the package build passes it (.github/workflows/build-packages.yml).";

    private static readonly Lazy<PackedPackages> s_current = new(Locate);

    private PackedPackages(string feedDirectory, string dotnetPackagePath, string version)
    {
        FeedDirectory = feedDirectory;
        DotnetPackagePath = dotnetPackagePath;
        Version = version;
    }

    /// <summary>
    /// Gets the packed packages. Fails the test when there is not exactly one Aspire.Hosting.Dotnet package or when it was
    /// packed without the .NET watch payloads, locally as on CI, so that a run cannot pass without testing them.
    /// </summary>
    public static PackedPackages Current => s_current.Value;

    /// <summary>
    /// Gets the folder of the packed packages, which the scenario workspaces use as a package source.
    /// </summary>
    public string FeedDirectory { get; }

    /// <summary>
    /// Gets the version of the packed Aspire packages.
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Gets the path of the packed Aspire.Hosting.Dotnet package.
    /// </summary>
    public string DotnetPackagePath { get; }

    private static PackedPackages Locate()
    {
        var feedDirectory = Environment.GetEnvironmentVariable(BuiltNuGetsPathVariable) is { Length: > 0 } builtNuGetsPath
            ? Path.GetFullPath(builtNuGetsPath)
            : TestSdkLocator.FindRepoRoot() is { } repoRoot
                ? Path.Combine(repoRoot, "artifacts", "packages", GetBuildConfiguration(), "Shipping")
                : null;
        if (feedDirectory is null || !Directory.Exists(feedDirectory))
        {
            Assert.Fail(
                $"No packed packages were found{(feedDirectory is null ? string.Empty : $" in '{feedDirectory}'")}. " +
                $"{PackInstructions} Or set {BuiltNuGetsPathVariable} to a folder of packed packages.");
        }

        // Other packages can start with the same name (Aspire.Hosting.Dotnet.<something>), so the nuspec decides.
        var candidates = Directory.EnumerateFiles(feedDirectory, $"{DotnetPackageId}.*.nupkg")
            .Where(static path => !path.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase))
            .Select(static path =>
            {
                using var package = NuGetPackage.Open(path);
                return (Path: path, package.Id, package.Version);
            })
            .Where(static candidate => string.Equals(candidate.Id, DotnetPackageId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count != 1)
        {
            Assert.Fail(
                $"Expected exactly one {DotnetPackageId} package in '{feedDirectory}', found {candidates.Count}: " +
                $"[{string.Join(", ", candidates.Select(static candidate => Path.GetFileName(candidate.Path)))}]. " +
                $"Delete stale packages and pack again. {PackInstructions}");
        }

        var (packagePath, _, version) = candidates[0];
        using (var package = NuGetPackage.Open(packagePath))
        {
            if (!package.Files.Any(static file => file.StartsWith($"tools/{DotnetWatchPayload.ToolsFolderName}/", StringComparison.Ordinal)))
            {
                Assert.Fail(
                    $"'{packagePath}' has no .NET watch payloads (tools/{DotnetWatchPayload.ToolsFolderName}/): it was packed " +
                    $"without them. {PackInstructions}");
            }
        }

        return new PackedPackages(feedDirectory, packagePath, version);
    }

    // The configuration of this test assembly selects the matching local package folder, as the template tests do.
    private static string GetBuildConfiguration() =>
        typeof(PackedPackages).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration is { Length: > 0 } configuration
            ? configuration
            : "Debug";
}
