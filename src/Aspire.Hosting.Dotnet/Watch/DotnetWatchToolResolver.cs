// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Aspire.Shared.DotnetWatch;
using Microsoft.Extensions.Configuration;
using Semver;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Finds the .NET watcher for a project's SDK and the watch host, and checks that the .NET installation has the runtimes
/// they need.
/// </summary>
/// <remarks>
/// <para>
/// A watcher loads MSBuild from the SDK it watches with, so it works only with SDKs of its own major. The
/// Aspire.Hosting.Dotnet package ships one watcher per supported SDK major under <c>tools/dotnet-watch/&lt;major&gt;/</c>,
/// and the watch host under <c>tools/dotnet-watch-host/</c>; the build stamps the pinned watcher versions, and whether
/// the package contains them, on this assembly (<see cref="DotnetWatchShippedPayloads"/>). Release SDKs of a pinned major
/// use its watcher. A prerelease SDK older than that watcher is unsupported, because the watcher needs a newer runtime and
/// SDK than the prerelease provides.
/// </para>
/// <para>
/// The shipped folders come from exactly one place, never from probing one place and then another: when this assembly is
/// loaded from a restored Aspire.Hosting.Dotnet package (for example by a prebuilt AppHost server for polyglot AppHosts,
/// which does not run the package's MSBuild targets), they are that package's <c>tools/</c> folders; otherwise they come
/// from the AppHost assembly's <see cref="ToolsDirectoryMetadataKey"/> and <see cref="WatchHostDirectoryMetadataKey"/>
/// metadata, which the package's <c>buildTransitive</c> targets stamp.
/// </para>
/// <para>
/// <see cref="ToolPathConfigurationKey"/> replaces the shipped watcher for every SDK major, and it is authoritative: when
/// it names no usable watcher, watching is unavailable rather than falling back to the shipped watcher. It names code
/// that the AppHost runs (see its remarks).
/// </para>
/// </remarks>
internal sealed class DotnetWatchToolResolver
{
    /// <summary>
    /// Configuration key, usually set as an environment variable, that replaces the shipped .NET watcher for every SDK
    /// major: a watcher folder, or the watcher assembly in it. A relative path resolves against the AppHost directory.
    /// </summary>
    /// <remarks>
    /// The AppHost starts the named watcher with <c>dotnet exec</c> in its own security context, so this value decides
    /// which code runs on the developer's machine: it is a code-execution trust point. Like the DCP and Dashboard path
    /// overrides, it is read from any AppHost configuration source (environment variables, command-line arguments, user
    /// secrets, <c>appsettings.json</c>), which carry the same trust as the AppHost's own code; it must not be filled
    /// from service or remote input. Like every variable with the <see cref="DotnetWatchHostProtocol.PrivateVariablePrefix"/>
    /// prefix, the watch host removes it from the watcher's environment, so watched services do not inherit it.
    /// </remarks>
    public const string ToolPathConfigurationKey = "ASPIRE_DOTNET_WATCH_TOOL_PATH";

    /// <summary>
    /// AppHost assembly metadata with the folder that has one watcher folder per SDK major.
    /// </summary>
    public const string ToolsDirectoryMetadataKey = "aspiredotnetwatchtoolsdir";

    /// <summary>
    /// AppHost assembly metadata with the folder of the watch host.
    /// </summary>
    public const string WatchHostDirectoryMetadataKey = "aspiredotnetwatchhostdir";

    private const string RestoreAndRebuildFixHint = "Restore and rebuild the AppHost project.";
    private const int MaxReportedProblems = 5;

    private readonly DotnetWatchShippedPayloads _shippedPayloads;
    private readonly string? _packageRoot;
    private readonly IReadOnlyDictionary<string, string> _appHostMetadata;
    private readonly string _appHostDirectory;
    private readonly string? _toolPathOverride;
    private readonly DotnetWatchRuntimeInventory _runtimeInventory;

    /// <summary>
    /// Creates a resolver for an AppHost.
    /// </summary>
    /// <param name="appHostAssembly">The AppHost assembly, which carries the location metadata.</param>
    /// <param name="appHostDirectory">The AppHost project directory, against which a relative override resolves.</param>
    /// <param name="configuration">The AppHost configuration, which can set <see cref="ToolPathConfigurationKey"/>.</param>
    /// <param name="runtimeInventory">The run's cache of installed runtimes.</param>
    public DotnetWatchToolResolver(
        Assembly? appHostAssembly,
        string appHostDirectory,
        IConfiguration configuration,
        DotnetWatchRuntimeInventory runtimeInventory)
        : this(
            DotnetWatchShippedPayloads.FromAssembly(typeof(DotnetWatchToolResolver).Assembly),
            typeof(DotnetWatchToolResolver).Assembly.Location,
            ReadAssemblyMetadata(appHostAssembly),
            appHostDirectory,
            configuration[ToolPathConfigurationKey],
            runtimeInventory)
    {
    }

    internal DotnetWatchToolResolver(
        DotnetWatchShippedPayloads shippedPayloads,
        string? hostingAssemblyPath,
        IReadOnlyDictionary<string, string> appHostMetadata,
        string appHostDirectory,
        string? toolPathOverride,
        DotnetWatchRuntimeInventory runtimeInventory)
    {
        _shippedPayloads = shippedPayloads;
        _packageRoot = GetPackageRoot(hostingAssemblyPath);
        _appHostMetadata = appHostMetadata;
        _appHostDirectory = appHostDirectory;
        _toolPathOverride = string.IsNullOrWhiteSpace(toolPathOverride) ? null : toolPathOverride;
        _runtimeInventory = runtimeInventory;
    }

    /// <summary>
    /// Returns the folder that has one shipped watcher folder per SDK major, or <see langword="null"/> when the AppHost
    /// does not record one. The folder is not checked.
    /// </summary>
    public static string? GetToolsDirectory(Assembly? appHostAssembly) =>
        GetShippedDirectory(
            DotnetWatchPayload.ToolsFolderName,
            ToolsDirectoryMetadataKey,
            GetPackageRoot(typeof(DotnetWatchToolResolver).Assembly.Location),
            ReadAssemblyMetadata(appHostAssembly),
            baseDirectory: null);

    /// <summary>
    /// Returns the folder of the watch host, and of the tools shipped with it, or <see langword="null"/> when the AppHost
    /// does not record one. The folder is not checked.
    /// </summary>
    public static string? GetWatchHostDirectory(Assembly? appHostAssembly) =>
        GetShippedDirectory(
            DotnetWatchPayload.WatchHostFolderName,
            WatchHostDirectoryMetadataKey,
            GetPackageRoot(typeof(DotnetWatchToolResolver).Assembly.Location),
            ReadAssemblyMetadata(appHostAssembly),
            baseDirectory: null);

    /// <summary>
    /// Finds the watcher for a project whose selected .NET SDK is <paramref name="sdkVersion"/>, for example
    /// <c>10.0.405</c> or <c>11.0.100-rc.2.26504.105</c>.
    /// </summary>
    public DotnetWatchResolution<DotnetWatchTool> ResolveTool(string sdkVersion)
    {
        if (!SemVersion.TryParse(sdkVersion, SemVersionStyles.Strict, out var sdk) || sdk.Major > int.MaxValue)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.UnsupportedSdk,
                $"The project selects the .NET SDK '{sdkVersion}', which is not a valid SDK version.",
                GetSupportedSdkFixHint());
        }

        var sdkMajor = (int)sdk.Major;
        if (_toolPathOverride is not null)
        {
            return ResolveOverride(_toolPathOverride, sdk, sdkMajor);
        }

        if (!_shippedPayloads.PinnedVersions.TryGetValue(sdkMajor, out var pinnedVersion))
        {
            var shipped = _shippedPayloads.PinnedVersions.Count == 0
                ? "has no .NET watchers"
                : $"has .NET watchers for SDK majors {FormatList(_shippedPayloads.PinnedVersions.Keys.Order().Select(static major => major.ToString(CultureInfo.InvariantCulture)), "and")} only";
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.UnsupportedSdk,
                $"The project selects the .NET SDK {sdk}, and Aspire.Hosting.Dotnet {shipped}.",
                GetSupportedSdkFixHint());
        }

        if (sdk.IsPrerelease && SemVersion.ComparePrecedence(sdk, pinnedVersion) < 0)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.UnsupportedSdk,
                $"The project selects the prerelease .NET SDK {sdk}, which is older than the .NET watcher {pinnedVersion} that Aspire.Hosting.Dotnet has for SDK major {sdkMajor}.",
                $"Select a release .NET SDK {sdkMajor}.x, or a prerelease that is not older than {pinnedVersion}, for the project, for example in its global.json.");
        }

        if (LocateShippedDirectory(DotnetWatchPayload.ToolsFolderName, ToolsDirectoryMetadataKey, out var toolsDirectory) is { } unavailable)
        {
            return unavailable;
        }

        var toolPath = Path.Combine(toolsDirectory, sdkMajor.ToString(CultureInfo.InvariantCulture), DotnetWatchPayload.ToolAssemblyFileName);
        var problems = new List<string>(DotnetWatchPayload.FindToolProblems(toolPath));

        // The build writes the Aspire runtimeconfig next to every GA watcher, whose own runtimeconfig requires the exact
        // runtime patch of its release. Without it, the runtime check would report a missing runtime on installations
        // with an older patch instead of the damaged payload. Prerelease watchers ship without it.
        var versionsRuntimeConfig = Path.Combine(Path.GetDirectoryName(toolPath)!, DotnetWatchPayload.VersionsRuntimeConfigFileName);
        if (!pinnedVersion.IsPrerelease && !File.Exists(versionsRuntimeConfig))
        {
            problems.Add($"The runtime configuration '{versionsRuntimeConfig}' does not exist.");
        }

        if (problems.Count == 0 && TryCreateWatcher(toolPath, problems) is { } watcher)
        {
            return DotnetWatchResolution<DotnetWatchTool>.Available(new(watcher, sdkMajor, pinnedVersion.ToString()));
        }

        return new DotnetWatchUnavailable(
            DotnetWatchUnavailableReason.PayloadIncomplete,
            $"The .NET watcher {pinnedVersion} for SDK major {sdkMajor} is incomplete. {FormatProblems(problems)}",
            RestoreAndRebuildFixHint);
    }

    /// <summary>
    /// Finds the watch host.
    /// </summary>
    public DotnetWatchResolution<DotnetExecTarget> ResolveWatchHost()
    {
        if (LocateShippedDirectory(DotnetWatchPayload.WatchHostFolderName, WatchHostDirectoryMetadataKey, out var watchHostDirectory) is { } unavailable)
        {
            return unavailable;
        }

        var problems = new List<string>(DotnetWatchPayload.FindWatchHostProblems(watchHostDirectory));
        if (problems.Count == 0)
        {
            try
            {
                return DotnetWatchResolution<DotnetExecTarget>.Available(DotnetWatchPayload.CreateWatchHostExecTarget(watchHostDirectory));
            }
            catch (InvalidDataException ex)
            {
                problems.Add(ex.Message);
            }
        }

        return new DotnetWatchUnavailable(
            DotnetWatchUnavailableReason.WatchHostMissing,
            $"The .NET watch host in '{watchHostDirectory}' is incomplete. {FormatProblems(problems)}",
            RestoreAndRebuildFixHint);
    }

    /// <summary>
    /// Checks that the .NET installation of the <c>dotnet</c> executable <paramref name="dotnetExecutablePath"/> has a
    /// runtime for each shared framework that <paramref name="target"/> references, and for each framework that those
    /// reference in turn, under the roll-forward policy that its launch passes. Returns <see langword="null"/> when it does.
    /// </summary>
    public async Task<DotnetWatchUnavailable?> CheckRuntimeAsync(DotnetExecTarget target, string dotnetExecutablePath, CancellationToken cancellationToken)
    {
        DotnetFrameworkResolution resolution;
        try
        {
            var installed = await _runtimeInventory.GetInstalledFrameworksAsync(dotnetExecutablePath, cancellationToken).ConfigureAwait(false);
            resolution = Resolve(installed);
            if (resolution.Problem is not null || resolution.Missing.Count > 0)
            {
                // The listing can be older than an installation that this method's own message asked for, so a failure is
                // reported only for a new one.
                _runtimeInventory.Forget(dotnetExecutablePath, installed);
                resolution = Resolve(await _runtimeInventory.GetInstalledFrameworksAsync(dotnetExecutablePath, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when ((ex is InvalidOperationException or TimeoutException or OperationCanceledException or IOException or Win32Exception) &&
            !cancellationToken.IsCancellationRequested)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.RuntimeMissing,
                $"The runtimes of the .NET installation of '{dotnetExecutablePath}' could not be listed: {ex.Message}",
                $"Make sure that '{dotnetExecutablePath}' belongs to a working .NET installation.");
        }

        if (resolution.Problem is { } problem)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.RuntimeMissing,
                $"The .NET installation of '{dotnetExecutablePath}' cannot resolve the shared frameworks of '{target.AssemblyPath}': {problem}",
                $"Make sure that '{dotnetExecutablePath}' belongs to a working .NET installation.");
        }

        if (resolution.Missing.Count == 0)
        {
            return null;
        }

        return new DotnetWatchUnavailable(
            DotnetWatchUnavailableReason.RuntimeMissing,
            $"'{target.AssemblyPath}' needs {FormatList(resolution.Missing.Select(DescribeMissingFramework), "and")}, or a newer version that the roll-forward policy {target.RollForward} allows, and the .NET installation of '{dotnetExecutablePath}' has none.",
            $"Install the missing .NET runtime into the .NET installation of '{dotnetExecutablePath}'.");

        // The launch passes --roll-forward, which takes precedence over DOTNET_ROLL_FORWARD and the files' settings, and
        // inherits DOTNET_ROLL_FORWARD_TO_PRERELEASE from this process, as the listing does.
        DotnetFrameworkResolution Resolve(IReadOnlyList<DotnetInstalledFramework> installed) => DotnetWatchPayload.ResolveFrameworks(
            target.RuntimeConfig,
            installed,
            environmentRollForward: null,
            commandLineRollForward: target.RollForward,
            rollForwardToPrerelease: DotnetWatchPayload.IsRollForwardToPrereleaseOn(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE")));

        static string DescribeMissingFramework(DotnetMissingFramework framework) =>
            framework.RequiredBy is { } requiredBy
                ? $"{framework.Name} {framework.Version} (which {requiredBy.Name} {requiredBy.Version} requires)"
                : $"{framework.Name} {framework.Version}";
    }

    // A restored package has the layout <root>/lib/<tfm>/Aspire.Hosting.Dotnet.dll, and NuGet extracts its nuspec into
    // <root> (as aspire.hosting.dotnet.nuspec in the global packages folder); a build output folder has neither.
    internal static string? GetPackageRoot(string? hostingAssemblyPath)
    {
        if (string.IsNullOrEmpty(hostingAssemblyPath) ||
            Path.GetDirectoryName(Path.GetFullPath(hostingAssemblyPath)) is not { } targetFrameworkDirectory ||
            Path.GetDirectoryName(targetFrameworkDirectory) is not { } libDirectory ||
            !string.Equals(Path.GetFileName(libDirectory), "lib", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(libDirectory) is not { } packageRoot ||
            !Directory.Exists(packageRoot))
        {
            return null;
        }

        return Directory.EnumerateFiles(packageRoot, "*.nuspec")
            .Any(static nuspec => string.Equals(Path.GetFileName(nuspec), "aspire.hosting.dotnet.nuspec", StringComparison.OrdinalIgnoreCase))
            ? packageRoot
            : null;
    }

    internal static IReadOnlyDictionary<string, string> ReadAssemblyMetadata(Assembly? assembly)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in assembly?.GetCustomAttributes<AssemblyMetadataAttribute>() ?? [])
        {
            if (attribute.Value is not null)
            {
                metadata.TryAdd(attribute.Key, attribute.Value);
            }
        }

        return metadata;
    }

    private DotnetWatchResolution<DotnetWatchTool> ResolveOverride(string value, SemVersion sdk, int sdkMajor)
    {
        const string fixHint = $"Set {ToolPathConfigurationKey} to a .NET watcher folder or its {DotnetWatchPayload.ToolAssemblyFileName}, or remove the setting.";

        string toolPath;
        try
        {
            var path = Path.GetFullPath(value, _appHostDirectory);
            toolPath = Directory.Exists(path) ? Path.Combine(path, DotnetWatchPayload.ToolAssemblyFileName) : path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.InvalidOverride,
                $"{ToolPathConfigurationKey} is '{value}', which is not a valid path: {ex.Message}",
                fixHint);
        }

        if (!File.Exists(toolPath))
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.InvalidOverride,
                $"{ToolPathConfigurationKey} is '{value}', but '{toolPath}' does not exist.",
                fixHint);
        }

        var problems = new List<string>(DotnetWatchPayload.FindToolProblems(toolPath));
        if (problems.Count > 0 || TryCreateWatcher(toolPath, problems) is not { } watcher)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.InvalidOverride,
                $"{ToolPathConfigurationKey} names the .NET watcher '{toolPath}', which is incomplete. {FormatProblems(problems)}",
                fixHint);
        }

        // A watcher runs on the runtime major of the SDKs it works with, because it loads their MSBuild. FindToolProblems
        // has already required the reference, but the file is read again here and can have changed in between.
        var runtime = watcher.RuntimeConfig.Frameworks.FirstOrDefault(static f => f.Name == DotnetWatchPayload.NetCoreFrameworkName);
        if (runtime is null)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.InvalidOverride,
                $"{ToolPathConfigurationKey} names '{toolPath}', whose runtime configuration '{watcher.RuntimeConfig.Path}' does not reference {DotnetWatchPayload.NetCoreFrameworkName}.",
                fixHint);
        }

        if (runtime.Version.Major != sdkMajor)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.OverrideForAnotherMajor,
                $"{ToolPathConfigurationKey} names the .NET watcher '{toolPath}', which works with .NET {runtime.Version.Major} SDKs, but the project selects the .NET SDK {sdk}.",
                $"Set {ToolPathConfigurationKey} to a .NET watcher for .NET {sdkMajor} SDKs, or remove the setting.");
        }

        return DotnetWatchResolution<DotnetWatchTool>.Available(new(watcher, sdkMajor, PinnedVersion: null));
    }

    // Returns null with the reason when the shipped folder is unknown, so that no other place is probed.
    private DotnetWatchUnavailable? LocateShippedDirectory(string folderName, string metadataKey, out string directory)
    {
        directory = string.Empty;
        if (_packageRoot is not null && !_shippedPayloads.Packed)
        {
            return new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.PayloadsNotPacked,
                $"Aspire.Hosting.Dotnet is loaded from the package '{_packageRoot}', which was built without the .NET watch tools.",
                GetPayloadsNotPackedFixHint());
        }

        if (GetShippedDirectory(folderName, metadataKey, _packageRoot, _appHostMetadata, _appHostDirectory) is { } shippedDirectory)
        {
            directory = shippedDirectory;
            return null;
        }

        return _shippedPayloads.Packed
            ? new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.AppHostMetadataMissing,
                $"The AppHost assembly has no '{metadataKey}' metadata, which the Aspire.Hosting.Dotnet package's build targets add to AppHost projects.",
                "Rebuild the AppHost project, which must reference Aspire.Hosting.Dotnet and be an Aspire AppHost project (IsAspireHost).")
            : new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.PayloadsNotPacked,
                "The Aspire.Hosting.Dotnet package that the AppHost uses was built without the .NET watch tools.",
                GetPayloadsNotPackedFixHint());
    }

    private static string? GetShippedDirectory(
        string folderName,
        string metadataKey,
        string? packageRoot,
        IReadOnlyDictionary<string, string> appHostMetadata,
        string? baseDirectory)
    {
        if (packageRoot is not null)
        {
            return Path.Combine(packageRoot, "tools", folderName) + Path.DirectorySeparatorChar;
        }

        if (!appHostMetadata.TryGetValue(metadataKey, out var directory) || string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var fullDirectory = baseDirectory is null ? directory : Path.GetFullPath(directory, baseDirectory);
        return Path.EndsInDirectorySeparator(fullDirectory) ? fullDirectory : fullDirectory + Path.DirectorySeparatorChar;
    }

    private static DotnetExecTarget? TryCreateWatcher(string toolPath, List<string> problems)
    {
        try
        {
            return DotnetWatchPayload.CreateWatcherExecTarget(toolPath);
        }
        catch (InvalidDataException ex)
        {
            problems.Add(ex.Message);
            return null;
        }
    }

    private string GetSupportedSdkFixHint()
    {
        var majors = _shippedPayloads.PinnedVersions.Keys.Order().Select(static major => major.ToString(CultureInfo.InvariantCulture)).ToList();
        return majors.Count == 0
            ? $"Set {ToolPathConfigurationKey} to a .NET watcher for the project's SDK major."
            : $"Select a .NET SDK with major version {FormatList(majors, "or")} for the project, for example in its global.json.";
    }

    private static string GetPayloadsNotPackedFixHint() =>
        "Use an Aspire.Hosting.Dotnet package that includes the .NET watch tools.";

    private static string FormatProblems(IReadOnlyList<string> problems)
    {
        var reported = string.Join(" ", problems.Take(MaxReportedProblems));
        return problems.Count > MaxReportedProblems
            ? $"{reported} ({problems.Count - MaxReportedProblems} more problems.)"
            : reported;
    }

    private static string FormatList(IEnumerable<string> items, string conjunction)
    {
        var list = items.ToList();
        return list.Count switch
        {
            0 => string.Empty,
            1 => list[0],
            2 => $"{list[0]} {conjunction} {list[1]}",
            _ => $"{string.Join(", ", list.Take(list.Count - 1))}, {conjunction} {list[^1]}",
        };
    }
}

/// <summary>
/// The .NET watchers that this build of Aspire.Hosting.Dotnet pins, by SDK major, and whether its package contains them
/// (the build's <c>IncludeDotnetWatchPayloads</c> setting).
/// </summary>
internal sealed record DotnetWatchShippedPayloads(IReadOnlyDictionary<int, SemVersion> PinnedVersions, bool Packed)
{
    internal const string PinnedVersionsMetadataKey = "AspireDotnetWatchPayloadVersions";
    internal const string PackedMetadataKey = "AspireDotnetWatchPayloadsPacked";

    /// <summary>
    /// Reads the values that the build stamps on <paramref name="assembly"/> (see
    /// <c>src/Aspire.Hosting.Dotnet/build/Aspire.Hosting.Dotnet.Watch.Payload.targets</c>), for example
    /// <c>10=10.0.405;11=11.0.101</c> and <c>true</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stamped versions cannot be parsed.</exception>
    public static DotnetWatchShippedPayloads FromAssembly(Assembly assembly)
    {
        var metadata = DotnetWatchToolResolver.ReadAssemblyMetadata(assembly);
        var pinnedVersions = new Dictionary<int, SemVersion>();
        if (metadata.TryGetValue(PinnedVersionsMetadataKey, out var versions))
        {
            foreach (var entry in versions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = entry.IndexOf('=');
                if (separator <= 0 ||
                    !int.TryParse(entry.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
                    !SemVersion.TryParse(entry[(separator + 1)..], SemVersionStyles.Strict, out var version))
                {
                    throw new InvalidOperationException($"The '{PinnedVersionsMetadataKey}' metadata of '{assembly.GetName().Name}' is not valid: '{versions}'.");
                }

                pinnedVersions[major] = version;
            }
        }

        var packed = metadata.TryGetValue(PackedMetadataKey, out var value) && bool.TryParse(value, out var isPacked) && isPacked;
        return new(pinnedVersions, packed);
    }
}
