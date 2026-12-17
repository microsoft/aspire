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
    /// Name of the .NET runtime's shared framework, which the runtime configuration of every watcher and of the watch host
    /// references.
    /// </summary>
    public const string NetCoreFrameworkName = "Microsoft.NETCore.App";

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
    /// Returns what is missing, unreadable, or invalid in the watcher whose assembly is <paramref name="toolAssemblyPath"/>,
    /// or an empty list when it can run.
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
    /// Returns what is missing, unreadable, or invalid in the watch host in <paramref name="watchHostDirectory"/>, and in
    /// the project evaluation adapter that ships next to it, or an empty list when they can run.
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
    /// Resolves the shared frameworks that <paramref name="runtimeConfig"/> references, and those that the selected
    /// frameworks reference in turn, against the frameworks of an installation as <c>dotnet --list-runtimes</c> reports
    /// them (<paramref name="installed"/>), as the .NET host does, and returns what the host could not resolve.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The policy of each reference comes from, in increasing precedence, its file's <c>runtimeOptions</c>, the reference
    /// itself, the <c>DOTNET_ROLL_FORWARD</c> environment variable (<paramref name="environmentRollForward"/>), and the
    /// <c>--roll-forward</c> option (<paramref name="commandLineRollForward"/>), which also apply to the references in the
    /// frameworks' own runtime configurations; the default is <c>Minor</c>
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/docs/design/features/framework-version-resolution.md#roll-forward"/>).
    /// The legacy <c>DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX</c> variable only changes that default, below the file's
    /// settings, and is not modeled: Aspire's launches pass <c>--roll-forward</c>, which overrides it.
    /// </para>
    /// <para>
    /// A framework satisfies a reference when it is not older by semantic version precedence (so <c>11.0.0-rc.1</c> never
    /// satisfies <c>11.0.0-rc.2</c>, and no prerelease satisfies its release) and the policy allows the step from the
    /// referenced version to it
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fx_reference.cpp#L9-L60"/>).
    /// Of those, the host selects the lowest version, or the highest for <c>LatestMinor</c> and <c>LatestMajor</c>,
    /// looking at releases first for a release reference unless <c>DOTNET_ROLL_FORWARD_TO_PRERELEASE</c> is <c>1</c>
    /// (<paramref name="rollForwardToPrerelease"/>), and then rolls a release forward to the latest patch of its major and
    /// minor version
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fxr/fx_resolver.cpp#L18-L320"/>).
    /// </para>
    /// <para>
    /// The host then reads the selected framework's own runtime configuration, in which, for example,
    /// <c>Microsoft.AspNetCore.App</c> 10.0.16 references <c>Microsoft.NETCore.App</c> 10.0.16. It reconciles each of its
    /// references with the earlier references to the same framework (the higher version, with the more restrictive
    /// settings of both), and starts over when that changes a framework that it already selected
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fxr/fx_resolver.cpp#L367-L569"/>).
    /// It never selects an older version instead, so an installation with <c>Microsoft.NETCore.App</c> 10.0.2 and
    /// <c>Microsoft.AspNetCore.App</c> 10.0.2 and 10.0.16 cannot run a program that references 10.0.0 of both.
    /// </para>
    /// <para>
    /// Unlike the host, which stops at the first framework that it cannot find, the resolution goes on with the other
    /// references, so that the result names every missing framework. The versions that the host ignores, those without a
    /// <c>.deps.json</c> file or listed in <c>DOTNET_DISABLE_RUNTIME_VERSIONS</c>, are not in the output of
    /// <c>--list-runtimes</c> either
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fxr/framework_info.cpp#L89-L103"/>).
    /// </para>
    /// </remarks>
    public static DotnetFrameworkResolution ResolveFrameworks(
        DotnetRuntimeConfig runtimeConfig,
        IReadOnlyList<DotnetInstalledFramework> installed,
        DotnetRollForward? environmentRollForward,
        DotnetRollForward? commandLineRollForward,
        bool rollForwardToPrerelease) =>
        new FrameworkResolver(runtimeConfig, installed, environmentRollForward, commandLineRollForward, rollForwardToPrerelease).Resolve();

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

    /// <summary>
    /// Returns whether a value of <c>DOTNET_ROLL_FORWARD_TO_PRERELEASE</c> turns on roll-forward to prereleases, as the .NET
    /// host reads it: with C's <c>atoi</c>, as the integer that the value starts with, which must be 1
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L30-L36"/>).
    /// For example, <c>1</c>, <c> 1</c>, <c>+01</c>, and <c>1abc</c> turn it on, while <c>0</c>, <c>-1</c>, <c>10</c>,
    /// <c>true</c>, and an empty value do not.
    /// </summary>
    public static bool IsRollForwardToPrereleaseOn(string? value)
    {
        var text = value.AsSpan().TrimStart();
        var negative = text.StartsWith("-");
        if (negative || text.StartsWith("+"))
        {
            text = text[1..];
        }

        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }

        return !negative && text[..digits].TrimStart('0') is "1";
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

    // Checks a runtime configuration of the watcher or the watch host, which must reference the .NET runtime. A file that
    // references no framework is valid, but the .NET host cannot start the program with it: without a "framework" or
    // "frameworks" property, as in {"runtimeOptions":{}}, the host runs the program as a self-contained application and
    // fails ("The application was run as a self-contained app because '<file>' did not specify a framework."), and with
    // an empty "frameworks" array it finds no runtime either
    // (https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L184-L205,
    // https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/fxr/standalone/hostpolicy_resolver.cpp#L312-L334).
    // Like the tool path override, the check requires the runtime by name rather than any framework. It applies only to
    // these programs: the runtime configurations of installed frameworks, which ReadRuntimeConfig also reads, can
    // reference no other framework.
    private static void AddRuntimeConfigProblem(string runtimeConfigPath, List<string> problems)
    {
        try
        {
            if (!ReadRuntimeConfig(runtimeConfigPath).Frameworks.Any(static framework => framework.Name == NetCoreFrameworkName))
            {
                problems.Add($"The runtime configuration '{runtimeConfigPath}' does not reference {NetCoreFrameworkName}.");
            }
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

    // The host's fx_reference_t: a framework reference with the settings that its policy, the legacy applyPatches setting,
    // and DOTNET_ROLL_FORWARD_TO_PRERELEASE give it.
    private sealed record FrameworkReference(
        string Name,
        SemVersion Version,
        CompatibilityRange Range,
        bool RollToHighestVersion,
        bool PreferRelease,
        bool ApplyPatches);

    // A port of the host's framework resolution (fx_resolver_t::resolve_frameworks and read_framework, linked from
    // ResolveFrameworks). It keeps the legacy applyPatches setting, which the host of .NET 11 no longer reads, as the host
    // of .NET 10 applies it, like RollForwardSettingsReader keeps it.
    private sealed class FrameworkResolver(
        DotnetRuntimeConfig runtimeConfig,
        IReadOnlyList<DotnetInstalledFramework> installed,
        DotnetRollForward? environmentRollForward,
        DotnetRollForward? commandLineRollForward,
        bool rollForwardToPrerelease)
    {
        // The host gives up after this many restarts. Each restart raises a version or narrows a policy, so few happen.
        private const int MaxRestarts = 100;

        private readonly ILookup<string, DotnetInstalledFramework> _installed = installed.ToLookup(static framework => framework.Name, StringComparer.Ordinal);

        // The effective reference to each framework, which survives restarts as in the host, with the framework whose runtime
        // configuration requires its version (null when the program's own does).
        private readonly Dictionary<string, (FrameworkReference Reference, DotnetInstalledFramework? RequiredBy)> _effective = new(StringComparer.Ordinal);

        // What the current pass selected or did not find.
        private readonly Dictionary<string, DotnetInstalledFramework> _selected = new(StringComparer.Ordinal);
        private readonly List<DotnetMissingFramework> _missing = [];
        private string? _problem;

        private enum Step
        {
            Done,
            Restart,
            Stop,
        }

        public DotnetFrameworkResolution Resolve()
        {
            for (var restarts = 0; ; restarts++)
            {
                _selected.Clear();
                _missing.Clear();
                var step = Read(runtimeConfig, parent: null, requiredBy: null);
                if (step == Step.Restart && restarts < MaxRestarts)
                {
                    continue;
                }

                return step switch
                {
                    Step.Done => new([.. _missing], Problem: null),
                    Step.Stop => new([], _problem),
                    _ => new([], $"The shared frameworks of '{runtimeConfig.Path}' did not resolve after {MaxRestarts} restarts."),
                };
            }
        }

        // Resolves the references of a runtime configuration: the program's own, or that of the framework requiredBy, which
        // the parent reference selected.
        private Step Read(DotnetRuntimeConfig config, FrameworkReference? parent, DotnetInstalledFramework? requiredBy)
        {
            var references = config.Frameworks.Select(reference => CreateReference(reference, config)).ToList();

            // The first reference to a framework is its effective reference until a reconciliation changes it.
            foreach (var reference in references)
            {
                _effective.TryAdd(reference.Name, (reference, requiredBy));
            }

            foreach (var original in references)
            {
                // A framework that rolls to its highest version rolls the frameworks that it references to theirs too.
                var reference = parent is { RollToHighestVersion: true } ? original with { RollToHighestVersion = true } : original;
                var (current, currentRequiredBy) = _effective[reference.Name];

                // Reconciliation: the higher version, with the more restrictive settings of both references, if the lower one
                // can roll forward to the higher version at all.
                var isHigher = SemVersion.ComparePrecedence(reference.Version, current.Version) >= 0;
                var (lower, higher) = isHigher ? (current, reference) : (reference, current);
                if (!IsCompatibleWithHigherVersion(lower, higher.Version))
                {
                    var (lowerRequiredBy, higherRequiredBy) = isHigher ? (currentRequiredBy, requiredBy) : (requiredBy, currentRequiredBy);
                    _problem =
                        $"{reference.Name} {lower.Version}, which {DescribeRequirer(lowerRequiredBy)} requires with the roll-forward policy {GetRollForward(lower)}, " +
                        $"does not roll forward to {higher.Version}, which {DescribeRequirer(higherRequiredBy)} requires.";
                    return Step.Stop;
                }

                var effective = higher with
                {
                    Range = (CompatibilityRange)Math.Min((int)higher.Range, (int)lower.Range),
                    RollToHighestVersion = higher.RollToHighestVersion || lower.RollToHighestVersion,
                    PreferRelease = higher.PreferRelease || lower.PreferRelease,
                    ApplyPatches = higher.ApplyPatches && lower.ApplyPatches,
                };
                var effectiveRequiredBy = SemVersion.ComparePrecedence(reference.Version, current.Version) > 0 ? requiredBy : currentRequiredBy;

                if (_selected.ContainsKey(reference.Name))
                {
                    // The pass selected the framework for the earlier effective reference; the host selects it again for the
                    // new one.
                    if (effective != current)
                    {
                        _effective[reference.Name] = (effective, effectiveRequiredBy);
                        return Step.Restart;
                    }

                    continue;
                }

                _effective[reference.Name] = (effective, effectiveRequiredBy);
                var missingIndex = _missing.FindIndex(missing => missing.Name == reference.Name);
                if (missingIndex >= 0)
                {
                    // Missing already: name the highest version that the frameworks require.
                    _missing[missingIndex] = new(reference.Name, effective.Version, effectiveRequiredBy);
                    continue;
                }

                if (Select(effective) is not { } framework)
                {
                    // The host stops here; going on names every missing framework.
                    _missing.Add(new(reference.Name, effective.Version, effectiveRequiredBy));
                    continue;
                }

                _selected.Add(reference.Name, framework);

                // A framework without a runtime configuration references no other framework, as for the host
                // (https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L394-L408).
                // The host finds a framework's files in the folder named after its version.
                var frameworkConfigPath = Path.Combine(framework.Location, framework.Version.ToString(), framework.Name + ".runtimeconfig.json");
                if (!File.Exists(frameworkConfigPath))
                {
                    continue;
                }

                DotnetRuntimeConfig frameworkConfig;
                try
                {
                    frameworkConfig = ReadRuntimeConfig(frameworkConfigPath);
                }
                catch (InvalidDataException ex)
                {
                    _problem = ex.Message;
                    return Step.Stop;
                }

                var step = Read(frameworkConfig, effective, framework);
                if (step != Step.Done)
                {
                    return step;
                }
            }

            return Step.Done;
        }

        private FrameworkReference CreateReference(DotnetFrameworkReference reference, DotnetRuntimeConfig config)
        {
            var rollForward = commandLineRollForward ?? environmentRollForward ?? reference.RollForward ?? config.RollForward ?? DotnetRollForward.Minor;
            return new(
                reference.Name,
                reference.Version,
                rollForward switch
                {
                    DotnetRollForward.Disable => CompatibilityRange.Exact,
                    DotnetRollForward.LatestPatch => CompatibilityRange.Patch,
                    DotnetRollForward.Minor or DotnetRollForward.LatestMinor => CompatibilityRange.Minor,
                    _ => CompatibilityRange.Major,
                },
                RollToHighestVersion: rollForward is DotnetRollForward.LatestMinor or DotnetRollForward.LatestMajor,
                // A release reference prefers releases unless DOTNET_ROLL_FORWARD_TO_PRERELEASE is 1
                // (https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/src/native/corehost/runtime_config.cpp#L278-L283).
                PreferRelease: !reference.Version.IsPrerelease && !rollForwardToPrerelease,
                ApplyPatches: reference.ApplyPatches ?? config.ApplyPatches ?? true);
        }

        // The version that the host selects for an effective reference, or null when it finds none.
        private DotnetInstalledFramework? Select(FrameworkReference reference)
        {
            var candidates = _installed[reference.Name];

            // Without roll-forward the host takes the referenced version only: for Disable, and for LatestPatch with the
            // legacy applyPatches=false on a release.
            if (reference.Range == CompatibilityRange.Exact ||
                (reference.Range == CompatibilityRange.Patch && !reference.ApplyPatches && !reference.Version.IsPrerelease))
            {
                return candidates.FirstOrDefault(framework => SemVersion.ComparePrecedence(framework.Version, reference.Version) == 0);
            }

            return (reference.PreferRelease ? Search(candidates, reference, releaseOnly: true) : null) ??
                Search(candidates, reference, releaseOnly: false);
        }

        private static DotnetInstalledFramework? Search(IEnumerable<DotnetInstalledFramework> candidates, FrameworkReference reference, bool releaseOnly)
        {
            // The lowest compatible version, or the highest for LatestMinor and LatestMajor. LatestPatch takes the lowest:
            // the roll to the latest patch below makes it the highest anyway.
            var rollToHighestVersion = reference.Range != CompatibilityRange.Patch && reference.RollToHighestVersion;
            DotnetInstalledFramework? best = null;
            foreach (var candidate in candidates)
            {
                if ((!releaseOnly || !candidate.Version.IsPrerelease) &&
                    SemVersion.ComparePrecedence(candidate.Version, reference.Version) >= 0 &&
                    IsCompatibleWithHigherVersion(reference, candidate.Version) &&
                    (best is null || (rollToHighestVersion ? IsNewer(candidate, best) : IsNewer(best, candidate))))
                {
                    best = candidate;
                }
            }

            // A release then rolls forward to the latest patch of its major and minor version.
            if (best is null || best.Version.IsPrerelease)
            {
                return best;
            }

            var start = best.Version;
            foreach (var candidate in candidates)
            {
                if ((!releaseOnly || !candidate.Version.IsPrerelease) &&
                    (reference.ApplyPatches || candidate.Version.Patch == start.Patch) &&
                    candidate.Version.Major == start.Major &&
                    candidate.Version.Minor == start.Minor &&
                    IsNewer(candidate, best))
                {
                    best = candidate;
                }
            }

            return best;

            static bool IsNewer(DotnetInstalledFramework candidate, DotnetInstalledFramework other) =>
                SemVersion.ComparePrecedence(candidate.Version, other.Version) > 0;
        }

        // A port of fx_reference_t::is_compatible_with_higher_version, for a version that is not lower than the reference's.
        private static bool IsCompatibleWithHigherVersion(FrameworkReference reference, SemVersion higherVersion)
        {
            var version = reference.Version;
            if (SemVersion.ComparePrecedence(version, higherVersion) == 0)
            {
                return true;
            }

            if (version.Major != higherVersion.Major && reference.Range < CompatibilityRange.Major)
            {
                return false;
            }

            if (version.Minor != higherVersion.Minor && reference.Range < CompatibilityRange.Minor)
            {
                return false;
            }

            if (version.Patch != higherVersion.Patch && reference.Range == CompatibilityRange.Patch && !reference.ApplyPatches)
            {
                return false;
            }

            return reference.Range != CompatibilityRange.Exact;
        }

        private static DotnetRollForward GetRollForward(FrameworkReference reference) => reference.Range switch
        {
            CompatibilityRange.Exact => DotnetRollForward.Disable,
            CompatibilityRange.Patch => DotnetRollForward.LatestPatch,
            CompatibilityRange.Minor => reference.RollToHighestVersion ? DotnetRollForward.LatestMinor : DotnetRollForward.Minor,
            _ => reference.RollToHighestVersion ? DotnetRollForward.LatestMajor : DotnetRollForward.Major,
        };

        private string DescribeRequirer(DotnetInstalledFramework? requiredBy) =>
            requiredBy is null ? $"'{runtimeConfig.Path}'" : $"{requiredBy.Name} {requiredBy.Version}";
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
/// What <see cref="DotnetWatchPayload.ResolveFrameworks"/> found: the shared frameworks that the installation lacks, or why
/// the frameworks cannot be resolved at all.
/// </summary>
/// <param name="Missing">Each framework that no installed version satisfies.</param>
/// <param name="Problem">Why the resolution stopped, for example an invalid runtime configuration of a framework, or
/// <see langword="null"/>.</param>
internal sealed record DotnetFrameworkResolution(IReadOnlyList<DotnetMissingFramework> Missing, string? Problem);

/// <summary>
/// A shared framework that an installation lacks.
/// </summary>
/// <param name="Name">The framework's name.</param>
/// <param name="Version">The highest version that is required.</param>
/// <param name="RequiredBy">The framework whose runtime configuration requires that version, or <see langword="null"/>
/// when the program's own does.</param>
internal sealed record DotnetMissingFramework(string Name, SemVersion Version, DotnetInstalledFramework? RequiredBy);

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
