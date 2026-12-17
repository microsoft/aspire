// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Aspire.Tests.Utils;

/// <summary>
/// Finds a .NET SDK of a given major version for tests that run real SDK builds, evaluations, or watchers.
/// </summary>
/// <remarks>
/// Installations are searched in this order, and the newest SDK of the requested major in the first
/// installation that has one wins:
/// <list type="number">
/// <item><description>
/// <c>artifacts/bin/dotnet-&lt;major&gt;</c>, provisioned by <c>tests/workloads.proj</c>. CI installs these pinned
/// SDKs for test projects that set <c>RequiresTestSdk</c> (see <c>.github/workflows/run-tests.yml</c>).
/// </description></item>
/// <item><description>
/// The installation named by <see cref="DotnetRootOverrideVariable"/>, for local runs against installed SDKs.
/// </description></item>
/// <item><description><c>DOTNET_ROOT</c>, then the <c>dotnet</c> found on <c>PATH</c>.</description></item>
/// </list>
/// A missing SDK fails the test on GitHub Actions, where provisioning is expected to work, and skips it
/// everywhere else (local runs, Azure DevOps agents, and Helix, which do not provision these SDKs).
/// </remarks>
internal static class TestSdkLocator
{
    /// <summary>
    /// The environment variable that points the locator at a .NET installation, for example
    /// <c>/usr/local/share/dotnet</c>, when the provisioned test SDKs are not present.
    /// </summary>
    public const string DotnetRootOverrideVariable = "ASPIRE_TEST_DOTNET_ROOT";

    private static readonly ConcurrentDictionary<int, Lazy<TestSdk?>> s_sdks = new();

    /// <summary>
    /// Returns the SDK of <paramref name="major"/> that tests should use, or <see langword="null"/> if none is found.
    /// </summary>
    public static TestSdk? Find(int major)
    {
        return s_sdks.GetOrAdd(major, static m => new Lazy<TestSdk?>(() => FindCore(m))).Value;
    }

    /// <summary>
    /// Returns every SDK of <paramref name="major"/> in the candidate installations and in every installation whose
    /// <c>dotnet</c> is on <c>PATH</c>, newest first, for tests that need a particular feature band or an SDK that is not
    /// provisioned (they skip when it is missing).
    /// </summary>
    public static IReadOnlyList<TestSdk> FindAll(int major)
    {
        var roots = GetCandidateRoots(major).Concat(FindDotnetExecutablesOnPath().Select(Path.GetDirectoryName).OfType<string>());
        return
        [
            .. roots
                .Select(Path.GetFullPath)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .SelectMany(root => FindSdks(root, major))
                .OrderByDescending(static sdk => sdk.Version, Comparer<string>.Create(TestSdk.CompareVersions)),
        ];
    }

    /// <summary>
    /// Returns the SDK of <paramref name="major"/>. Fails the test on GitHub Actions and skips it elsewhere when
    /// the SDK is missing.
    /// </summary>
    public static TestSdk Require(int major)
    {
        if (Find(major) is { } sdk)
        {
            return sdk;
        }

        var message =
            $"No .NET SDK {major}.x was found. Provision the test SDKs with " +
            "'dotnet build tests/workloads.proj -p:SkipPackageCheckForTemplatesTesting=true' (installs " +
            $"artifacts/bin/dotnet-{major}), or set {DotnetRootOverrideVariable} to a .NET installation that has an " +
            $"SDK {major}.x.";

        if (PlatformDetection.IsRunningOnGithubActions)
        {
            Assert.Fail($"{message} GitHub Actions jobs of test projects with RequiresTestSdk=true provision it.");
        }

        Assert.Skip(message);
        return null!;
    }

    private static TestSdk? FindCore(int major)
    {
        foreach (var root in GetCandidateRoots(major))
        {
            if (FindNewestSdk(root, major) is { } sdk)
            {
                return sdk;
            }
        }

        return null;
    }

    private static IEnumerable<string> GetCandidateRoots(int major)
    {
        if (FindRepoRoot() is { } repoRoot)
        {
            yield return Path.Combine(repoRoot, "artifacts", "bin", $"dotnet-{major}");
        }

        if (Environment.GetEnvironmentVariable(DotnetRootOverrideVariable) is { Length: > 0 } overrideRoot)
        {
            yield return overrideRoot;
        }

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot)
        {
            yield return dotnetRoot;
        }

        if (FindDotnetExecutableOnPath() is { } dotnetExecutable && Path.GetDirectoryName(dotnetExecutable) is { } dotnetDirectory)
        {
            yield return dotnetDirectory;
        }
    }

    private static TestSdk? FindNewestSdk(string root, int major)
    {
        TestSdk? newest = null;
        foreach (var candidate in FindSdks(root, major))
        {
            if (newest is null || TestSdk.CompareVersions(candidate.Version, newest.Version) > 0)
            {
                newest = candidate;
            }
        }

        return newest;
    }

    private static IEnumerable<TestSdk> FindSdks(string root, int major)
    {
        var fullRoot = Path.GetFullPath(root);
        if (!File.Exists(Path.Combine(fullRoot, TestSdk.DotnetExecutableFileName)) || !Directory.Exists(Path.Combine(fullRoot, "sdk")))
        {
            yield break;
        }

        foreach (var sdkDirectory in Directory.EnumerateDirectories(Path.Combine(fullRoot, "sdk")))
        {
            var version = Path.GetFileName(sdkDirectory);

            // A folder without dotnet.dll is a partial or interrupted install, not a usable SDK.
            if (TestSdk.GetMajor(version) == major && File.Exists(Path.Combine(sdkDirectory, "dotnet.dll")))
            {
                yield return new TestSdk(fullRoot, version);
            }
        }
    }

    private static string? FindDotnetExecutableOnPath() => FindDotnetExecutablesOnPath().FirstOrDefault();

    private static IEnumerable<string> FindDotnetExecutablesOnPath()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, TestSdk.DotnetExecutableFileName);
            if (!File.Exists(candidate))
            {
                continue;
            }

            // Package managers commonly put a symbolic link on PATH (for example /usr/local/bin/dotnet ->
            // /usr/local/share/dotnet/dotnet); the SDKs live next to the link's target.
            yield return File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName ?? candidate;
        }
    }

    /// <summary>
    /// Returns the root of the repository checkout that contains the test assembly, or <see langword="null"/> when the
    /// tests run outside a checkout.
    /// </summary>
    internal static string? FindRepoRoot()
    {
        // Git worktrees have a ".git" file instead of a directory. Test runs outside a checkout (Helix) have neither.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}

/// <summary>
/// A .NET SDK found by <see cref="TestSdkLocator"/>.
/// </summary>
/// <param name="DotnetRoot">The .NET installation that contains the SDK and the <c>dotnet</c> executable.</param>
/// <param name="Version">The SDK version, for example <c>10.0.405</c> or <c>11.0.100-rc.2.26504.105</c>.</param>
internal sealed record TestSdk(string DotnetRoot, string Version)
{
    internal static string DotnetExecutableFileName { get; } = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>The SDK's major version.</summary>
    public int Major => GetMajor(Version);

    /// <summary>The full path of the installation's <c>dotnet</c> executable.</summary>
    public string DotnetExecutablePath => Path.Combine(DotnetRoot, DotnetExecutableFileName);

    /// <summary>The SDK folder, for example <c>&lt;root&gt;/sdk/10.0.405</c>.</summary>
    public string SdkDirectory => Path.Combine(DotnetRoot, "sdk", Version);

    /// <summary>
    /// Prepares the environment of a child process so that <c>dotnet</c> commands resolve to this installation and
    /// not to the repository's SDK that runs the tests.
    /// </summary>
    public void ApplyTo(IDictionary<string, string?> environment)
    {
        environment["DOTNET_ROOT"] = DotnetRoot;
        environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";

        environment.TryGetValue("PATH", out var path);
        environment["PATH"] = string.IsNullOrEmpty(path) ? DotnetRoot : DotnetRoot + Path.PathSeparator + path;

        // Tests run under `dotnet test` inherit MSBuild locations of the repository's SDK. A child build with
        // another SDK would then load the wrong SDK resolvers, targets, or MSBuild.
        environment.Remove("MSBuildSDKsPath");
        environment.Remove("MSBuildExtensionsPath");
        environment.Remove("MSBUILD_EXE_PATH");
        environment.Remove("DOTNET_HOST_PATH");
    }

    /// <summary>
    /// Writes a <c>global.json</c> into <paramref name="directory"/> that selects exactly this SDK, because an
    /// installation with several SDKs otherwise picks its newest one.
    /// </summary>
    public string WriteGlobalJson(string directory)
    {
        var path = Path.Combine(directory, "global.json");
        var content = new { sdk = new { version = Version, rollForward = "disable", allowPrerelease = true } };
        File.WriteAllText(path, JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    internal static int GetMajor(string version)
    {
        var dot = version.IndexOf('.');
        return dot > 0 && int.TryParse(version.AsSpan(0, dot), out var major) ? major : -1;
    }

    // SDK folder names are SemVer 2.0 versions such as "10.0.405" or "11.0.100-rc.2.26504.105". A release sorts
    // above any prerelease of the same version; prerelease labels compare ordinally, which is enough to pick the
    // newest of the SDKs that test machines install.
    internal static int CompareVersions(string left, string right)
    {
        var (leftCore, leftLabel) = Split(left);
        var (rightCore, rightLabel) = Split(right);

        var coreComparison = leftCore.CompareTo(rightCore);
        if (coreComparison != 0)
        {
            return coreComparison;
        }

        return (leftLabel, rightLabel) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => string.CompareOrdinal(leftLabel, rightLabel)
        };

        static (System.Version Core, string? Label) Split(string version)
        {
            var dash = version.IndexOf('-');
            var core = dash < 0 ? version : version[..dash];
            return (System.Version.TryParse(core, out var parsed) ? parsed : new System.Version(0, 0), dash < 0 ? null : version[(dash + 1)..]);
        }
    }
}
