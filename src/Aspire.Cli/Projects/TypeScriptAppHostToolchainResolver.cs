// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.TypeSystem;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Projects;

internal enum TypeScriptAppHostToolchain
{
    Npm,
    Bun,
    Yarn,
    Pnpm,
    Deno
}

internal static class TypeScriptAppHostToolchainResolver
{
    private const string PackageJsonFileName = "package.json";
    private const string BunLockFileName = "bun.lock";
    private const string BunBinaryLockFileName = "bun.lockb";
    private const string YarnLockFileName = "yarn.lock";
    private const string YarnClassicLockFileVersionLine = "# yarn lockfile v1";
    private const string YarnConfigFileName = ".yarnrc.yml";
    private const string NpmShrinkwrapFileName = "npm-shrinkwrap.json";
    private const string PackageLockFileName = "package-lock.json";
    private const string PnpmLockFileName = "pnpm-lock.yaml";
    private const string PnpmWorkspaceFileName = "pnpm-workspace.yaml";
    private const string DenoLockFileName = "deno.lock";
    private const string DenoJsonFileName = "deno.json";
    private const string DenoJsoncFileName = "deno.jsonc";

    public static bool IsTypeScriptLanguage(LanguageInfo? language)
    {
        return language is not null &&
            (language.LanguageId.Value.Equals(KnownLanguageId.TypeScript, StringComparison.OrdinalIgnoreCase) ||
             language.LanguageId.Value.Equals(KnownLanguageId.TypeScriptAlias, StringComparison.OrdinalIgnoreCase));
    }

    public static TypeScriptAppHostToolchain Resolve(DirectoryInfo appHostDirectory, IEnvironment environment, ILogger? logger)
    {
        var resolution = ResolveWithReason(appHostDirectory, environment);
        logger?.LogDebug(
            "Selected TypeScript AppHost package manager '{PackageManager}' because {Reason}.",
            GetCommandName(resolution.Toolchain),
            resolution.Reason);

        return resolution.Toolchain;
    }

    internal static TypeScriptAppHostToolchainResolution ResolveWithReason(DirectoryInfo appHostDirectory, IEnvironment environment)
    {
        foreach (var candidateDirectory in EnumerateCandidateDirectories(appHostDirectory, environment))
        {
            if (TryGetToolchainFromPackageJson(candidateDirectory, out var configuredToolchain, out var reason))
            {
                return new(configuredToolchain, reason);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, BunLockFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Bun, BunLockFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, BunBinaryLockFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Bun, BunBinaryLockFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, PnpmLockFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Pnpm, PnpmLockFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, PnpmWorkspaceFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Pnpm, PnpmWorkspaceFileName, candidateDirectory);
            }

            var yarnLockFilePath = Path.Combine(candidateDirectory.FullName, YarnLockFileName);
            if (File.Exists(yarnLockFilePath))
            {
                if (IsYarnClassicLockFile(yarnLockFilePath))
                {
                    throw CreateYarnClassicNotSupportedException($"the Yarn lockfile at {yarnLockFilePath}");
                }

                return CreateLockFileResolution(TypeScriptAppHostToolchain.Yarn, YarnLockFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, YarnConfigFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Yarn, YarnConfigFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, DenoLockFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Deno, DenoLockFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, DenoJsonFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Deno, DenoJsonFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, DenoJsoncFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Deno, DenoJsoncFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, NpmShrinkwrapFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Npm, NpmShrinkwrapFileName, candidateDirectory);
            }

            if (File.Exists(Path.Combine(candidateDirectory.FullName, PackageLockFileName)))
            {
                return CreateLockFileResolution(TypeScriptAppHostToolchain.Npm, PackageLockFileName, candidateDirectory);
            }
        }

        // A pnpm workspace can contain packages several directories deep. Only inherit this
        // explicit workspace marker from farther up, not unrelated package.json files or lockfiles.
        if (FindAncestorPnpmWorkspace(appHostDirectory, environment) is { } workspaceDirectory)
        {
            return CreateLockFileResolution(TypeScriptAppHostToolchain.Pnpm, PnpmWorkspaceFileName, workspaceDirectory);
        }

        return new(TypeScriptAppHostToolchain.Npm, $"no package manager marker found in {appHostDirectory.FullName} or an eligible parent directory");
    }

    internal static DirectoryInfo? FindAncestorPnpmWorkspace(DirectoryInfo directory, IEnvironment environment)
    {
        for (var parent = directory.Parent; parent is not null && ShouldSearchParentDirectory(parent, environment); parent = parent.Parent)
        {
            if (File.Exists(Path.Combine(parent.FullName, PnpmWorkspaceFileName)))
            {
                return parent;
            }
        }

        return null;
    }

    public static string[] GetRequiredCommands(TypeScriptAppHostToolchain toolchain)
    {
        return toolchain switch
        {
            TypeScriptAppHostToolchain.Npm => ["npm", "npx"],
            _ => [GetCommandName(toolchain)]
        };
    }

    public static string GetCommandName(TypeScriptAppHostToolchain toolchain)
    {
        return toolchain switch
        {
            TypeScriptAppHostToolchain.Npm => "npm",
            TypeScriptAppHostToolchain.Bun => "bun",
            TypeScriptAppHostToolchain.Yarn => "yarn",
            TypeScriptAppHostToolchain.Pnpm => "pnpm",
            TypeScriptAppHostToolchain.Deno => "deno",
            _ => throw new ArgumentOutOfRangeException(nameof(toolchain), toolchain, null)
        };
    }

    public static string GetInstallCommand(TypeScriptAppHostToolchain toolchain)
    {
        return $"{GetCommandName(toolchain)} install";
    }

    public static string GetDisplayName(TypeScriptAppHostToolchain toolchain)
    {
        return toolchain switch
        {
            TypeScriptAppHostToolchain.Npm => "Node.js",
            TypeScriptAppHostToolchain.Bun => "Bun",
            TypeScriptAppHostToolchain.Yarn => "Yarn",
            TypeScriptAppHostToolchain.Pnpm => "pnpm",
            TypeScriptAppHostToolchain.Deno => "Deno",
            _ => throw new ArgumentOutOfRangeException(nameof(toolchain), toolchain, null)
        };
    }

    public static RuntimeSpec ApplyToRuntimeSpec(RuntimeSpec baseRuntimeSpec, TypeScriptAppHostToolchain toolchain, DirectoryInfo appHostDirectory)
    {
        if (toolchain == TypeScriptAppHostToolchain.Npm)
        {
            return baseRuntimeSpec;
        }

        var tsConfigFileName = GetTsConfigFileName(baseRuntimeSpec);

        return new RuntimeSpec
        {
            Language = baseRuntimeSpec.Language,
            DisplayName = $"TypeScript ({GetDisplayName(toolchain)})",
            CodeGenLanguage = baseRuntimeSpec.CodeGenLanguage,
            DetectionPatterns = baseRuntimeSpec.DetectionPatterns,
            Initialize = baseRuntimeSpec.Initialize,
            InstallDependencies = CreateInstallCommand(toolchain, appHostDirectory),
            PreExecute = CreatePreExecuteCommands(toolchain, tsConfigFileName),
            Execute = CreateExecuteCommand(toolchain, tsConfigFileName),
            WatchExecute = CreateWatchCommand(toolchain, tsConfigFileName),
            PublishExecute = baseRuntimeSpec.PublishExecute,
            ExtensionLaunchCapability = toolchain == TypeScriptAppHostToolchain.Deno
                ? KnownCapabilities.Deno
                : baseRuntimeSpec.ExtensionLaunchCapability,
            // DENO_CERT is supported across the Deno 2 range. NODE_EXTRA_CA_CERTS, inherited from
            // the Node runtime spec, is only available in Deno 2.8 and later.
            // https://docs.deno.com/runtime/reference/env_variables/#special-environment-variables
            CertificateBundleEnvironmentVariable = toolchain == TypeScriptAppHostToolchain.Deno
                ? "DENO_CERT"
                : baseRuntimeSpec.CertificateBundleEnvironmentVariable,
            MigrationFiles = baseRuntimeSpec.MigrationFiles
        };
    }

    private static CommandSpec CreateInstallCommand(TypeScriptAppHostToolchain toolchain, DirectoryInfo appHostDirectory)
    {
        // Honor an AppHost-owned workspace directly. For a nested AppHost without its own workspace,
        // GuestRuntime checks whether pnpm considers it a member before overriding isolation.
        string[] args = toolchain == TypeScriptAppHostToolchain.Pnpm &&
            !File.Exists(Path.Combine(appHostDirectory.FullName, PnpmWorkspaceFileName))
            ? ["install", "--ignore-workspace"]
            : ["install"];

        return new CommandSpec
        {
            Command = GetCommandName(toolchain),
            Args = args,
            DisplayName = string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.InstallingPackagesWithToolFormat, GetDisplayName(toolchain))
        };
    }

    private static CommandSpec[] CreatePreExecuteCommands(TypeScriptAppHostToolchain toolchain, string tsConfigFileName)
    {
        return
        [
            toolchain switch
            {
                TypeScriptAppHostToolchain.Bun => new CommandSpec
                {
                    Command = "bun",
                    Args = ["run", "tsc", "--noEmit", "-p", tsConfigFileName],
                    DisplayName = InteractionServiceStrings.TypeCheckingAppHost
                },
                TypeScriptAppHostToolchain.Yarn => new CommandSpec
                {
                    Command = "yarn",
                    Args = ["run", "tsc", "--noEmit", "-p", tsConfigFileName],
                    DisplayName = InteractionServiceStrings.TypeCheckingAppHost
                },
                TypeScriptAppHostToolchain.Pnpm => new CommandSpec
                {
                    Command = "pnpm",
                    Args = ["exec", "tsc", "--noEmit", "-p", tsConfigFileName],
                    DisplayName = InteractionServiceStrings.TypeCheckingAppHost
                },
                // Deno type-checks with its own compiler and config (deno.json), so there is no
                // tsc/tsconfig step. Use the unstable spelling because the shorter alias was not
                // added until Deno 2.4: https://github.com/denoland/deno/releases/tag/v2.4.0.
                TypeScriptAppHostToolchain.Deno => new CommandSpec
                {
                    Command = "deno",
                    Args = ["check", "--unstable-sloppy-imports", "{appHostFile}"],
                    DisplayName = InteractionServiceStrings.TypeCheckingAppHost
                },
                _ => throw new ArgumentOutOfRangeException(nameof(toolchain), toolchain, null)
            }
        ];
    }

    private static CommandSpec CreateExecuteCommand(TypeScriptAppHostToolchain toolchain, string tsConfigFileName)
    {
        return toolchain switch
        {
            TypeScriptAppHostToolchain.Bun => new CommandSpec
            {
                Command = "bun",
                Args = ["run", "{appHostFile}"]
            },
            TypeScriptAppHostToolchain.Yarn => new CommandSpec
            {
                Command = "yarn",
                Args = ["run", "tsx", "--tsconfig", tsConfigFileName, "{appHostFile}"]
            },
            TypeScriptAppHostToolchain.Pnpm => new CommandSpec
            {
                Command = "pnpm",
                Args = ["exec", "tsx", "--tsconfig", tsConfigFileName, "{appHostFile}"]
            },
            // Deno runs the AppHost as its own runtime (no tsx transpiler). Unlike Node/Bun, Deno is
            // not permissive for package.json projects: APIs like Deno.env/Deno.serve throw NotCapable
            // without flags (and error non-interactively rather than prompting). The AppHost needs
            // full host access, so `-A` grants all permissions, mirroring how Node/Bun run unrestricted.
            TypeScriptAppHostToolchain.Deno => new CommandSpec
            {
                Command = "deno",
                Args = ["run", "-A", "--unstable-sloppy-imports", "{appHostFile}"]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(toolchain), toolchain, null)
        };
    }

    private static CommandSpec CreateWatchCommand(TypeScriptAppHostToolchain toolchain, string tsConfigFileName)
    {
        return toolchain switch
        {
            TypeScriptAppHostToolchain.Bun => new CommandSpec
            {
                Command = "bun",
                Args =
                [
                    "run",
                    "nodemon",
                    "--signal", "SIGTERM",
                    "--watch", ".",
                    "--ext", "ts,mts",
                    "--ignore", "node_modules/",
                    "--ignore", ".aspire/modules/",
                    "--exec", $"bun run tsc --noEmit -p {tsConfigFileName} && bun run \"{{appHostFile}}\""
                ]
            },
            TypeScriptAppHostToolchain.Yarn => new CommandSpec
            {
                Command = "yarn",
                Args =
                [
                    "exec",
                    "nodemon",
                    "--signal", "SIGTERM",
                    "--watch", ".",
                    "--ext", "ts,mts",
                    "--ignore", "node_modules/",
                    "--ignore", ".aspire/modules/",
                    "--exec", $"yarn run tsc --noEmit -p {tsConfigFileName} && yarn run tsx --tsconfig {tsConfigFileName} \"{{appHostFile}}\""
                ]
            },
            TypeScriptAppHostToolchain.Pnpm => new CommandSpec
            {
                Command = "pnpm",
                Args =
                [
                    "exec",
                    "nodemon",
                    "--signal", "SIGTERM",
                    "--watch", ".",
                    "--ext", "ts,mts",
                    "--ignore", "node_modules/",
                    "--ignore", ".aspire/modules/",
                    "--exec", $"pnpm exec tsc --noEmit -p {tsConfigFileName} && pnpm exec tsx --tsconfig {tsConfigFileName} \"{{appHostFile}}\""
                ]
            },
            // Deno has a native file watcher, so nodemon is unnecessary. `--check` makes each restart
            // type-check before running, matching the nodemon "tsc --noEmit && run" behavior other
            // toolchains emulate. `-A` grants full permissions as on the non-watch execute command.
            TypeScriptAppHostToolchain.Deno => new CommandSpec
            {
                Command = "deno",
                Args = ["run", "-A", "--unstable-sloppy-imports", "--check", "--watch", "{appHostFile}"]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(toolchain), toolchain, null)
        };
    }

    private static string GetTsConfigFileName(RuntimeSpec runtimeSpec)
    {
        var args = runtimeSpec.Execute.Args;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--tsconfig", StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return "tsconfig.apphost.json";
    }

    private static bool TryGetToolchainFromPackageJson(DirectoryInfo appHostDirectory, out TypeScriptAppHostToolchain toolchain, out string reason)
    {
        toolchain = default;
        reason = string.Empty;

        var packageJsonPath = Path.Combine(appHostDirectory.FullName, PackageJsonFileName);
        if (!File.Exists(packageJsonPath))
        {
            return false;
        }

        try
        {
            var packageJson = JsonNode.Parse(File.ReadAllText(packageJsonPath), documentOptions: ConfigurationHelper.ParseOptions) as JsonObject;
            if (packageJson?["packageManager"] is not JsonValue packageManagerValue ||
                !packageManagerValue.TryGetValue<string>(out var packageManager) ||
                string.IsNullOrWhiteSpace(packageManager))
            {
                return false;
            }

            var packageManagerName = packageManager.Split('@', 2)[0];
            if (TryParseToolchain(packageManagerName, out toolchain))
            {
                if (toolchain == TypeScriptAppHostToolchain.Yarn && IsYarnClassicPackageManager(packageManager))
                {
                    throw CreateYarnClassicNotSupportedException($"'{packageManager}' in {packageJsonPath}");
                }

                if (toolchain == TypeScriptAppHostToolchain.Deno && IsDenoPreV2PackageManager(packageManager))
                {
                    throw new DenoVersionNotSupportedException(
                        $"Deno versions earlier than 2 are not supported for TypeScript AppHosts because dependency restore requires Deno 2 or later. " +
                        $"Upgrade '{packageManager}' in {packageJsonPath} to Deno 2 or later.");
                }

                reason = $"packageManager '{packageManager}' found in {packageJsonPath}";
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or IOException
            or UnauthorizedAccessException or SecurityException
            or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryParseToolchain(string packageManagerName, out TypeScriptAppHostToolchain toolchain)
    {
        TypeScriptAppHostToolchain? result = packageManagerName.ToLowerInvariant() switch
        {
            "npm" => TypeScriptAppHostToolchain.Npm,
            "bun" => TypeScriptAppHostToolchain.Bun,
            "yarn" => TypeScriptAppHostToolchain.Yarn,
            "pnpm" => TypeScriptAppHostToolchain.Pnpm,
            "deno" => TypeScriptAppHostToolchain.Deno,
            _ => null
        };

        toolchain = result ?? default;
        return result.HasValue;
    }

    private static bool IsYarnClassicPackageManager(string packageManager)
    {
        const string yarnPackageManagerPrefix = "yarn@";

        if (!packageManager.StartsWith(yarnPackageManagerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var version = packageManager[yarnPackageManagerPrefix.Length..];
        return version.Length > 0 &&
            version[0] == '1' &&
            (version.Length == 1 || !char.IsAsciiDigit(version[1]));
    }

    private static bool IsDenoPreV2PackageManager(string packageManager)
    {
        const string denoPackageManagerPrefix = "deno@";

        if (!packageManager.StartsWith(denoPackageManagerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var version = packageManager[denoPackageManagerPrefix.Length..];
        var majorEnd = version.IndexOfAny('.', '-', '+');
        var majorText = majorEnd >= 0 ? version[..majorEnd] : version;
        return int.TryParse(majorText, out var majorVersion) && majorVersion < 2;
    }

    private static YarnClassicNotSupportedException CreateYarnClassicNotSupportedException(string upgradeTarget)
    {
        return new YarnClassicNotSupportedException(
            $"Yarn Classic is not supported for TypeScript AppHosts. Upgrade {upgradeTarget} to Yarn 4 or later, or use npm, pnpm, Bun, or Deno.");
    }

    private static bool IsYarnClassicLockFile(string yarnLockFilePath)
    {
        try
        {
            var linesRead = 0;
            foreach (var line in File.ReadLines(yarnLockFilePath))
            {
                if (line.Trim().Equals(YarnClassicLockFileVersionLine, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                linesRead++;
                if (linesRead >= 5)
                {
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or SecurityException or NotSupportedException)
        {
            return false;
        }

        return false;
    }

    private static IEnumerable<DirectoryInfo> EnumerateCandidateDirectories(DirectoryInfo appHostDirectory, IEnvironment environment)
    {
        yield return appHostDirectory;

        // Only use the immediate parent as a fallback so a project folder can provide
        // workspace-level hints without inheriting unrelated markers from higher directories.
        var parentDirectory = appHostDirectory.Parent;
        if (parentDirectory is not null && ShouldSearchParentDirectory(parentDirectory, environment))
        {
            yield return parentDirectory;
        }
    }

    internal static bool ShouldSearchParentDirectory(DirectoryInfo parentDirectory, IEnvironment environment, string? homeDirectory = null)
    {
        var isWindows = environment.IsWindows();
        var isMacOS = environment.IsMacOS();
        var pathComparison = isWindows || isMacOS
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        // Root and home directories are not project folders. They can contain unrelated user-level
        // files, so package manager markers there should not influence TypeScript AppHost projects.
        var parentPath = Path.TrimEndingDirectorySeparator(parentDirectory.FullName);
        if (string.Equals(parentPath, Path.TrimEndingDirectorySeparator(parentDirectory.Root.FullName), pathComparison))
        {
            return false;
        }

        homeDirectory ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(homeDirectory) ||
            !string.Equals(parentPath, Path.TrimEndingDirectorySeparator(Path.GetFullPath(homeDirectory)), pathComparison);
    }

    private static TypeScriptAppHostToolchainResolution CreateLockFileResolution(TypeScriptAppHostToolchain toolchain, string markerName, DirectoryInfo directory)
    {
        return new(toolchain, $"{markerName} found in {directory.FullName}");
    }
}

internal readonly record struct TypeScriptAppHostToolchainResolution(TypeScriptAppHostToolchain Toolchain, string Reason);
