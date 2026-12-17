// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.RegularExpressions;
using Semver;

namespace Aspire.Shared.DotnetWatch;

/// <summary>
/// Layout, validation, and runtime requirements of the .NET watchers that the Aspire.Hosting.Dotnet package ships under
/// <c>tools/dotnet-watch/&lt;SDK major&gt;/</c>, and of the watch host under <c>tools/dotnet-watch-host/</c>.
/// </summary>
/// <remarks>
/// A watcher payload is the <c>tools/&lt;tfm&gt;/any/</c> folder of the <c>Microsoft.DotNet.HotReload.Watch.Aspire</c>
/// tool package without its satellite resource assemblies. Its <c>deps.json</c> still lists them, which the .NET host
/// treats as informational
/// (<see href="https://github.com/dotnet/runtime/blob/4c3c15ce09e962942f29778d5b36f55beb3b9f98/src/native/corehost/hostpolicy/deps_resolver.cpp#L366-L382"/>),
/// so validation checks only <c>runtime</c> assets.
/// </remarks>
internal static partial class DotnetWatchPayload
{
    /// <summary>
    /// Package ID and file name prefix of the .NET watcher.
    /// </summary>
    public const string ToolName = "Microsoft.DotNet.HotReload.Watch.Aspire";

    /// <summary>
    /// File name of the .NET watcher assembly.
    /// </summary>
    public const string ToolAssemblyFileName = ToolName + ".dll";

    /// <summary>
    /// Runtime configuration that Aspire writes next to each GA watcher: upstream's own runtimeconfig with both shared
    /// frameworks lowered to <c>&lt;major&gt;.0.0</c>.
    /// </summary>
    /// <remarks>
    /// Upstream builds each watcher to require the exact runtime patch of its release
    /// (<see href="https://github.com/dotnet/dotnet/blob/13555f31c663b9fca05fc48a172e8be68c334d5c/src/sdk/Directory.Build.targets#L56-L80"/>),
    /// so the watcher would not start on machines that do not have that patch yet. With this file and
    /// <see cref="WatcherRollForward"/>, it runs on the newest installed patch of its major. Prerelease watchers have no
    /// such file and use their own runtimeconfig, as does a watcher that the tool path override names without one; a
    /// shipped GA watcher without it is incomplete.
    /// </remarks>
    public const string VersionsRuntimeConfigFileName = ToolName + ".versions.runtimeconfig.json";

    /// <summary>
    /// Package folder, under <c>tools/</c>, that has one watcher folder per SDK major.
    /// </summary>
    public const string ToolsFolderName = "dotnet-watch";

    /// <summary>
    /// Package folder, under <c>tools/</c>, of the watch host.
    /// </summary>
    public const string WatchHostFolderName = "dotnet-watch-host";

    /// <summary>
    /// Roll-forward policy that every watcher launch passes on the command line: the default policy, stated explicitly
    /// so that a <c>DOTNET_ROLL_FORWARD</c> in the user's environment cannot run a watcher on another runtime major or
    /// stop it from starting. Services that a watcher starts still inherit that variable.
    /// </summary>
    public const DotnetRollForward WatcherRollForward = DotnetRollForward.Minor;

    /// <summary>
    /// Roll-forward policy of watch host launches: the host targets the lowest supported runtime major and runs on the
    /// runtime of whichever SDK runs the watcher.
    /// </summary>
    public const DotnetRollForward WatchHostRollForward = DotnetRollForward.Major;

    /// <summary>
    /// The hot reload agents that a watcher injects into the services it starts, relative to the watcher's folder. Its
    /// <c>deps.json</c> does not list them.
    /// </summary>
    public static IReadOnlyList<string> HotReloadAgentPaths { get; } =
    [
        "hotreload/net6.0/Microsoft.AspNetCore.Watch.BrowserRefresh.dll",
        "hotreload/net6.0/Microsoft.Extensions.DotNetDeltaApplier.dll",
        "hotreload/net10.0/Microsoft.Extensions.DotNetDeltaApplier.dll",
    ];

    private static readonly JsonDocumentOptions s_jsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Returns what is missing or unreadable in the watcher whose assembly is <paramref name="toolAssemblyPath"/>, or an
    /// empty list when it can run.
    /// </summary>
    public static IReadOnlyList<string> FindToolProblems(string toolAssemblyPath)
    {
        var problems = FindApplicationProblems(toolAssemblyPath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(toolAssemblyPath))!;
        foreach (var agent in HotReloadAgentPaths)
        {
            var agentPath = Path.Combine(directory, agent.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(agentPath))
            {
                problems.Add($"The hot reload agent '{agentPath}' does not exist.");
            }
        }

        var versionsRuntimeConfig = GetVersionsRuntimeConfigPath(toolAssemblyPath);
        if (File.Exists(versionsRuntimeConfig))
        {
            AddRuntimeConfigProblem(versionsRuntimeConfig, problems);
        }

        return problems;
    }

    /// <summary>
    /// Returns what is missing or unreadable in the watch host in <paramref name="watchHostDirectory"/>, and in the project
    /// evaluation adapter that ships next to it, or an empty list when they can run.
    /// </summary>
    /// <remarks>
    /// The adapter runs on the runtime and MSBuild of the SDK whose projects it evaluates, never on its own runtime
    /// configuration, so its assembly and the project of its SDK query are all it needs here.
    /// </remarks>
    public static IReadOnlyList<string> FindWatchHostProblems(string watchHostDirectory)
    {
        var problems = FindApplicationProblems(Path.Combine(watchHostDirectory, DotnetWatchHostProtocol.AssemblyFileName));
        foreach (var fileName in new[] { DotnetWatchProjectEvaluationProtocol.AssemblyFileName, DotnetWatchProjectEvaluationProtocol.SdkQueryProjectFileName })
        {
            var path = Path.Combine(watchHostDirectory, fileName);
            if (!File.Exists(path))
            {
                problems.Add($"'{path}' does not exist.");
            }
        }

        return problems;
    }

    /// <summary>
    /// Describes how to start the watcher whose assembly is <paramref name="toolAssemblyPath"/>: with the Aspire
    /// <see cref="VersionsRuntimeConfigFileName"/> next to it when there is one, otherwise with its own runtimeconfig.
    /// </summary>
    /// <exception cref="InvalidDataException">The runtime configuration cannot be read.</exception>
    public static DotnetExecTarget CreateWatcherExecTarget(string toolAssemblyPath)
    {
        var fullPath = Path.GetFullPath(toolAssemblyPath);
        var versionsRuntimeConfig = GetVersionsRuntimeConfigPath(fullPath);
        var runtimeConfig = File.Exists(versionsRuntimeConfig) ? versionsRuntimeConfig : Path.ChangeExtension(fullPath, ".runtimeconfig.json");
        return new(fullPath, ReadRuntimeConfig(runtimeConfig), Path.ChangeExtension(fullPath, ".deps.json"), WatcherRollForward);
    }

    /// <summary>
    /// Describes how to start the watch host in <paramref name="watchHostDirectory"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The runtime configuration cannot be read.</exception>
    public static DotnetExecTarget CreateWatchHostExecTarget(string watchHostDirectory)
    {
        var assemblyPath = Path.GetFullPath(Path.Combine(watchHostDirectory, DotnetWatchHostProtocol.AssemblyFileName));
        return new(
            assemblyPath,
            ReadRuntimeConfig(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json")),
            Path.ChangeExtension(assemblyPath, ".deps.json"),
            WatchHostRollForward);
    }

    /// <summary>
    /// Reads the shared-framework references and roll-forward settings of a <c>runtimeconfig.json</c> file, as the
    /// .NET host does.
    /// </summary>
    /// <remarks>
    /// The shape, with the settings that matter here (see
    /// <see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/docs/design/features/framework-version-resolution.md"/>):
    /// <code>
    /// {
    ///   // Comments and trailing commas are allowed.
    ///   "runtimeOptions": {
    ///     "rollForward": "Major",                                 // or the legacy "rollForwardOnNoCandidateFx": 0-2 and "applyPatches"
    ///     "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },  // or "frameworks": [ ... ]
    ///     "frameworks": [
    ///       { "name": "Microsoft.AspNetCore.App", "version": "10.0.0", "rollForward": "LatestPatch" },
    ///     ],
    ///   }
    /// }
    /// </code>
    /// Like the host, it rejects a file that mixes <c>rollForward</c> with the legacy settings
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L504-L515"/>)
    /// or references a framework twice
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L370-L391"/>).
    /// </remarks>
    /// <exception cref="InvalidDataException">The file does not exist or is not a valid runtime configuration.</exception>
    public static DotnetRuntimeConfig ReadRuntimeConfig(string path)
    {
        using var document = ParseJson(path, "runtime configuration");
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("runtimeOptions", out var options) ||
            options.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"The runtime configuration '{path}' has no 'runtimeOptions' object.");
        }

        var settings = new RollForwardSettingsReader(path);
        var (rollForward, applyPatches) = settings.Read(options);

        var frameworks = new List<DotnetFrameworkReference>();
        if (options.TryGetProperty("framework", out var framework))
        {
            frameworks.Add(ReadFramework(framework, settings, path));
        }

        if (options.TryGetProperty("frameworks", out var frameworkArray))
        {
            if (frameworkArray.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"The runtime configuration '{path}' has a 'frameworks' value that is not an array.");
            }

            foreach (var item in frameworkArray.EnumerateArray())
            {
                frameworks.Add(ReadFramework(item, settings, path));
            }
        }

        if (frameworks.GroupBy(static f => f.Name, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1) is { } duplicate)
        {
            throw new InvalidDataException($"The runtime configuration '{path}' references the framework '{duplicate.Key}' more than once.");
        }

        return new(path, frameworks, rollForward, applyPatches);
    }

    /// <summary>
    /// Parses the output of <c>dotnet --list-runtimes</c>.
    /// </summary>
    /// <remarks>
    /// One line per installed shared framework: name, version, and the folder that has the framework's versions, for
    /// example:
    /// <code>
    /// Microsoft.AspNetCore.App 10.0.16 [/usr/local/share/dotnet/shared/Microsoft.AspNetCore.App]
    /// Microsoft.NETCore.App 11.0.0-rc.2.26504.105 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
    /// </code>
    /// The folder can contain spaces. Lines without this shape, or with a version that is not a semantic version, are
    /// ignored.
    /// </remarks>
    public static IReadOnlyList<DotnetInstalledFramework> ParseListRuntimes(string output)
    {
        var frameworks = new List<DotnetInstalledFramework>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = ListRuntimesLineRegex().Match(line);
            if (match.Success && SemVersion.TryParse(match.Groups["version"].Value, SemVersionStyles.Strict, out var version))
            {
                frameworks.Add(new(match.Groups["name"].Value, version, match.Groups["location"].Value));
            }
        }

        return frameworks;
    }

    /// <summary>
    /// Returns the framework references of <paramref name="runtimeConfig"/> that no framework in
    /// <paramref name="installed"/> satisfies, with the .NET host's roll-forward rules.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The policy of each reference comes from, in increasing precedence, the file's <c>runtimeOptions</c>, the reference
    /// itself, the <c>DOTNET_ROLL_FORWARD</c> environment variable (<paramref name="environmentRollForward"/>), and the
    /// <c>--roll-forward</c> option (<paramref name="commandLineRollForward"/>); the default is <c>Minor</c>
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/docs/design/features/framework-version-resolution.md#roll-forward"/>).
    /// The legacy <c>DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX</c> variable only changes that default, below the file's
    /// settings, and is not modeled: Aspire's launches pass <c>--roll-forward</c>, which overrides it.
    /// </para>
    /// <para>
    /// A framework satisfies a reference when it is not older by semantic version precedence (so
    /// <c>11.0.0-rc.1</c> never satisfies <c>11.0.0-rc.2</c>, and no prerelease satisfies its release) and the policy
    /// allows the step from the referenced version to it. A release reference may still roll forward to a prerelease when
    /// no release qualifies, and a prerelease reference may roll forward to a release, so prerelease ordering, not
    /// <c>DOTNET_ROLL_FORWARD_TO_PRERELEASE</c>, decides whether a framework exists; that variable only changes which
    /// one the host picks
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fx_reference.cpp#L9-L58"/>).
    /// </para>
    /// <para>
    /// Each reference is checked on its own. The host also resolves the references between shared frameworks (each
    /// <c>Microsoft.AspNetCore.App</c> version requires the matching <c>Microsoft.NETCore.App</c>), which installations
    /// of matching runtime patches satisfy.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<DotnetFrameworkReference> FindMissingFrameworks(
        DotnetRuntimeConfig runtimeConfig,
        IReadOnlyList<DotnetInstalledFramework> installed,
        DotnetRollForward? environmentRollForward,
        DotnetRollForward? commandLineRollForward)
    {
        var missing = new List<DotnetFrameworkReference>();
        foreach (var reference in runtimeConfig.Frameworks)
        {
            var rollForward = commandLineRollForward ?? environmentRollForward ?? reference.RollForward ?? runtimeConfig.RollForward ?? DotnetRollForward.Minor;
            var applyPatches = reference.ApplyPatches ?? runtimeConfig.ApplyPatches ?? true;
            if (!installed.Any(framework =>
                string.Equals(framework.Name, reference.Name, StringComparison.Ordinal) &&
                CanRollForward(reference.Version, framework.Version, rollForward, applyPatches)))
            {
                missing.Add(reference);
            }
        }

        return missing;
    }

    /// <summary>
    /// Parses a roll-forward policy name as the .NET host does (case-insensitive), or returns <see langword="null"/>.
    /// </summary>
    public static DotnetRollForward? ParseRollForward(string? value)
    {
        foreach (var rollForward in Enum.GetValues<DotnetRollForward>())
        {
            if (string.Equals(rollForward.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                return rollForward;
            }
        }

        return null;
    }

    // A port of the .NET host's fx_reference_t::is_compatible_with_higher_version, with the "no downgrades" rule.
    private static bool CanRollForward(SemVersion required, SemVersion candidate, DotnetRollForward rollForward, bool applyPatches)
    {
        var comparison = SemVersion.ComparePrecedence(candidate, required);
        if (comparison <= 0)
        {
            return comparison == 0;
        }

        var range = rollForward switch
        {
            DotnetRollForward.Disable => CompatibilityRange.Exact,
            DotnetRollForward.LatestPatch => CompatibilityRange.Patch,
            DotnetRollForward.Minor or DotnetRollForward.LatestMinor => CompatibilityRange.Minor,
            _ => CompatibilityRange.Major,
        };

        if (candidate.Major != required.Major && range < CompatibilityRange.Major)
        {
            return false;
        }

        if (candidate.Minor != required.Minor && range < CompatibilityRange.Minor)
        {
            return false;
        }

        if (candidate.Patch != required.Patch && range == CompatibilityRange.Patch && !applyPatches)
        {
            return false;
        }

        return range != CompatibilityRange.Exact;
    }

    private static List<string> FindApplicationProblems(string assemblyPath)
    {
        var problems = new List<string>();
        if (!File.Exists(assemblyPath))
        {
            problems.Add($"'{assemblyPath}' does not exist.");
            return problems;
        }

        AddRuntimeConfigProblem(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"), problems);
        AddMissingRuntimeAssets(Path.ChangeExtension(assemblyPath, ".deps.json"), problems);
        return problems;
    }

    private static void AddRuntimeConfigProblem(string runtimeConfigPath, List<string> problems)
    {
        try
        {
            ReadRuntimeConfig(runtimeConfigPath);
        }
        catch (InvalidDataException ex)
        {
            problems.Add(ex.Message);
        }
    }

    // A deps.json lists each library's assets per target. SDK 11 also writes each package asset's place in the
    // application's folder (localPath), for example:
    //   {
    //     "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0" },
    //     "targets": {
    //       ".NETCoreApp,Version=v11.0": {
    //         "Microsoft.CodeAnalysis.Common/5.12.0": {
    //           "runtime": { "lib/net10.0/Microsoft.CodeAnalysis.dll": { "assemblyVersion": "5.12.0.0", "localPath": "Microsoft.CodeAnalysis.dll" } },
    //           "resources": { "lib/net10.0/de/Microsoft.CodeAnalysis.resources.dll": { "locale": "de", "localPath": "de/Microsoft.CodeAnalysis.resources.dll" } }
    //         }
    //       }
    //     }
    //   }
    // The .NET host looks for an application's runtime asset at its localPath, relative to the application's folder, and
    // by its file name in that folder when it has none
    // (https://github.com/dotnet/runtime/blob/24c6643f2a90f4a6ee38e27f1811283e0ab5c79a/src/native/corehost/hostpolicy/deps_entry.cpp#L126-L168).
    // The host takes the assets of runtimepack libraries at their relative path, but only self-contained applications
    // have those, and these applications are framework-dependent. Resource assets are not checked (see the type remarks).
    private static void AddMissingRuntimeAssets(string depsFilePath, List<string> problems)
    {
        JsonDocument document;
        try
        {
            document = ParseJson(depsFilePath, "dependency manifest");
        }
        catch (InvalidDataException ex)
        {
            problems.Add(ex.Message);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("runtimeTarget", out var runtimeTarget) ||
                runtimeTarget.ValueKind != JsonValueKind.Object ||
                !runtimeTarget.TryGetProperty("name", out var targetName) ||
                targetName.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("targets", out var targets) ||
                targets.ValueKind != JsonValueKind.Object ||
                !targets.TryGetProperty(targetName.GetString()!, out var target) ||
                target.ValueKind != JsonValueKind.Object)
            {
                problems.Add($"The dependency manifest '{depsFilePath}' has no runtime target.");
                return;
            }

            var directory = Path.GetDirectoryName(depsFilePath)!;
            foreach (var library in target.EnumerateObject())
            {
                if (library.Value.ValueKind != JsonValueKind.Object ||
                    !library.Value.TryGetProperty("runtime", out var runtimeAssets) ||
                    runtimeAssets.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var asset in runtimeAssets.EnumerateObject())
                {
                    // "_._" marks a library that has no assets for this target.
                    if (Path.GetFileName(asset.Name) == "_._")
                    {
                        continue;
                    }

                    var relativePath = asset.Value.ValueKind == JsonValueKind.Object &&
                        asset.Value.TryGetProperty("localPath", out var localPath) &&
                        localPath.ValueKind == JsonValueKind.String &&
                        localPath.GetString() is { Length: > 0 } localPathValue
                            ? localPathValue.Replace('/', Path.DirectorySeparatorChar)
                            : Path.GetFileName(asset.Name);
                    var assetPath = Path.Combine(directory, relativePath);
                    if (!File.Exists(assetPath))
                    {
                        problems.Add($"The runtime asset '{assetPath}' that '{depsFilePath}' lists does not exist.");
                    }
                }
            }
        }
    }

    private static string GetVersionsRuntimeConfigPath(string toolAssemblyPath) =>
        Path.ChangeExtension(toolAssemblyPath, ".versions.runtimeconfig.json");

    // The stream overload skips a UTF-8 byte order mark, which the host also accepts.
    private static JsonDocument ParseJson(string path, string description)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonDocument.Parse(stream, s_jsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"The {description} '{path}' cannot be read: {ex.Message}", ex);
        }
    }

    private static DotnetFrameworkReference ReadFramework(JsonElement element, RollForwardSettingsReader settings, string path)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("name", out var name) ||
            name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { Length: > 0 } frameworkName ||
            !element.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.String ||
            !SemVersion.TryParse(version.GetString(), SemVersionStyles.Strict, out var frameworkVersion))
        {
            throw new InvalidDataException($"The runtime configuration '{path}' has a framework reference without a valid name and version.");
        }

        var (rollForward, applyPatches) = settings.Read(element);
        return new(frameworkName, frameworkVersion, rollForward, applyPatches);
    }

    [GeneratedRegex(@"^(?<name>\S+) (?<version>\S+) \[(?<location>.*)\]$")]
    private static partial Regex ListRuntimesLineRegex();

    private enum CompatibilityRange
    {
        Exact,
        Patch,
        Minor,
        Major,
    }

    // Reads rollForward, or the legacy rollForwardOnNoCandidateFx and applyPatches, from runtimeOptions or a framework
    // reference. Like the host, it rejects a file that uses both kinds of settings anywhere.
    private sealed class RollForwardSettingsReader(string path)
    {
        private bool _hasRollForward;
        private bool _hasLegacySettings;

        public (DotnetRollForward? RollForward, bool? ApplyPatches) Read(JsonElement element)
        {
            DotnetRollForward? rollForward = null;
            bool? applyPatches = null;

            if (element.TryGetProperty("rollForward", out var value))
            {
                rollForward = (value.ValueKind == JsonValueKind.String ? ParseRollForward(value.GetString()) : null)
                    ?? throw new InvalidDataException($"The runtime configuration '{path}' has an invalid 'rollForward' value.");
                _hasRollForward = true;
            }

            if (element.TryGetProperty("applyPatches", out var patches))
            {
                applyPatches = patches.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new InvalidDataException($"The runtime configuration '{path}' has an invalid 'applyPatches' value."),
                };
                _hasLegacySettings = true;
            }

            if (element.TryGetProperty("rollForwardOnNoCandidateFx", out var legacy))
            {
                // 0 rolls forward on patches only, 1 on minor versions, and 2 on major versions.
                rollForward = (legacy.ValueKind == JsonValueKind.Number && legacy.TryGetInt32(out var legacyValue) ? legacyValue : -1) switch
                {
                    0 => DotnetRollForward.LatestPatch,
                    1 => DotnetRollForward.Minor,
                    2 => DotnetRollForward.Major,
                    _ => throw new InvalidDataException($"The runtime configuration '{path}' has an invalid 'rollForwardOnNoCandidateFx' value."),
                };
                _hasLegacySettings = true;
            }

            if (_hasRollForward && _hasLegacySettings)
            {
                throw new InvalidDataException(
                    $"The runtime configuration '{path}' uses both 'rollForward' and 'rollForwardOnNoCandidateFx' or 'applyPatches'.");
            }

            return (rollForward, applyPatches);
        }
    }
}

/// <summary>
/// A .NET roll-forward policy, as in <c>runtimeconfig.json</c>, <c>DOTNET_ROLL_FORWARD</c>, and <c>--roll-forward</c>.
/// </summary>
internal enum DotnetRollForward
{
    Disable,
    LatestPatch,
    Minor,
    LatestMinor,
    Major,
    LatestMajor,
}

/// <summary>
/// A shared-framework reference of a runtime configuration, with its own roll-forward settings when it has any.
/// </summary>
internal sealed record DotnetFrameworkReference(string Name, SemVersion Version, DotnetRollForward? RollForward, bool? ApplyPatches);

/// <summary>
/// The shared-framework references and file-wide roll-forward settings of a <c>runtimeconfig.json</c> file.
/// </summary>
internal sealed record DotnetRuntimeConfig(
    string Path,
    IReadOnlyList<DotnetFrameworkReference> Frameworks,
    DotnetRollForward? RollForward,
    bool? ApplyPatches);

/// <summary>
/// A shared framework that <c>dotnet --list-runtimes</c> reports: its name, version, and the folder of its versions.
/// </summary>
internal sealed record DotnetInstalledFramework(string Name, SemVersion Version, string Location);

/// <summary>
/// A framework-dependent program that Aspire starts with <c>dotnet exec</c>: a .NET watcher or the watch host.
/// </summary>
/// <param name="AssemblyPath">The program's assembly.</param>
/// <param name="RuntimeConfig">The runtime configuration that the launch passes with <c>--runtimeconfig</c>.</param>
/// <param name="DepsFilePath">The dependency manifest that the launch passes with <c>--depsfile</c>.</param>
/// <param name="RollForward">The roll-forward policy that the launch passes with <c>--roll-forward</c>.</param>
internal sealed record DotnetExecTarget(string AssemblyPath, DotnetRuntimeConfig RuntimeConfig, string DepsFilePath, DotnetRollForward RollForward)
{
    /// <summary>
    /// Returns the arguments of the <c>dotnet</c> executable that start the program, to which callers append the program's
    /// own arguments:
    /// <c>exec --roll-forward &lt;policy&gt; --runtimeconfig &lt;file&gt; --depsfile &lt;file&gt; &lt;assembly&gt;</c>.
    /// </summary>
    public IReadOnlyList<string> GetExecArguments() =>
        ["exec", "--roll-forward", RollForward.ToString(), "--runtimeconfig", RuntimeConfig.Path, "--depsfile", DepsFilePath, AssemblyPath];
}
