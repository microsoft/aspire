// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Validates the JavaScript workspace state for a workspace and its member apps.
// Runs at publish-mode Dockerfile generation time and at run-mode installer
// startup (BeforeStartEvent), NOT at AppHost construction. Errors therefore
// surface as `aspire publish` / run-mode resource errors that read like "my repo
// configuration is wrong" rather than "my .NET code threw".
//
// The validator collects ALL discovered problems into a SINGLE
// DistributedApplicationException (line-oriented message) so the user can fix
// everything in one pass instead of one problem per publish round-trip.
//
// It reuses the cached WorkspaceInfo from WorkspaceMemberDiscovery (computed once
// per workspace) so it does not re-walk the filesystem that the cache-stable
// install layer already walked.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.JavaScript.Internal.Workspace;

internal static class WorkspaceConfigurationValidator
{
    /// <summary>
    /// Validates the workspace configuration for <paramref name="workspace"/> and every member app in
    /// <paramref name="memberApps"/>, throwing a single aggregated <see cref="DistributedApplicationException"/>
    /// when any problem is found. Validation is idempotent: it runs at most once per workspace (multiple
    /// member apps share one workspace installer / Docker context, so they would otherwise re-validate).
    /// </summary>
    /// <param name="workspace">The workspace resource.</param>
    /// <param name="memberApps">
    /// The member apps belonging to this workspace. These are typed as <see cref="IResource"/> because in
    /// publish mode <c>PublishAsDockerFile</c> replaces each <see cref="JavaScriptAppResource"/> in the model
    /// with a container resource that shares its annotations; validation only reads those annotations.
    /// </param>
    /// <param name="isPublishMode">
    /// <see langword="true"/> when running in publish/deploy mode. Publish-only checks (lockfile presence,
    /// pnpm-10 <c>injectWorkspacePackages</c>, and Yarn Berry <c>PublishAsPackageScript</c>) only fire in
    /// this mode because in run mode the workspace installer has not executed yet and no Dockerfile is generated.
    /// </param>
    public static void Validate(JavaScriptWorkspaceResource workspace, IReadOnlyList<IResource> memberApps, bool isPublishMode)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(memberApps);

        // Idempotency: a single workspace is shared by all its member apps (one installer, one Docker
        // context). Each member's publish callback / the single BeforeStart handler would otherwise
        // re-run the same checks; mark the workspace validated after the first successful pass (see the
        // end of this method) so a pass that threw still re-validates if the host is retried in-process.
        if (workspace.TryGetLastAnnotation<WorkspaceValidatedAnnotation>(out _))
        {
            return;
        }

        var root = workspace.WorkingDirectory;
        var configuredPm = workspace.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var pm)
            ? pm.ExecutableName
            : ConfiguredPackageManagerFromType(workspace);

        var diagnostics = new List<string>();

        // 1. Root directory exists. Without it, nothing else can be checked.
        if (!Directory.Exists(root))
        {
            diagnostics.Add($"Workspace root '{root}' does not exist.");
            ThrowIfAny(workspace.Name, diagnostics);
            return;
        }

        // 2. Root manifest / lockfile presence.
        var manifests = WorkspaceManifestDiscovery.Discover(root);
        if (!manifests.HasPackageJson)
        {
            diagnostics.Add($"Workspace root '{root}' is missing package.json.");
        }
        if (isPublishMode && !manifests.HasLockfile)
        {
            diagnostics.Add(
                $"Workspace root '{root}' has no recognized lockfile " +
                $"(expected one of: {string.Join(", ", WorkspaceManifestDiscovery.RecognizedLockfileNames)}). " +
                "Run the package manager's install at the workspace root before publishing.");
        }

        // 3. Member discovery (reuses the cached WorkspaceInfo). Detect patterns that resolved to zero
        //    members. Glob shapes themselves are no longer rejected: the expander resolves the full
        //    pnpm/npm/yarn/bun glob vocabulary (recursive **, single-segment *, negation), so the only
        //    pattern-level failure left is "matched nothing", which the check below reports.
        var rawPatterns = ReadDeclaredPatterns(root, configuredPm);
        var workspaceInfo = workspace.GetWorkspaceInfo(configuredPm);
        if (rawPatterns.Count > 0 && workspaceInfo.WorkspaceDirs.Count == 0)
        {
            diagnostics.Add(
                $"Workspace pattern(s) {string.Join(", ", rawPatterns.Select(p => $"'{p}'"))} in '{root}' " +
                "did not match any directory containing a package.json.");
        }

        // 4. Package-manager <-> lockfile / pnpm-workspace.yaml / packageManager-field consistency.
        if (!string.IsNullOrEmpty(configuredPm))
        {
            ValidatePackageManagerConsistency(root, configuredPm, diagnostics);
        }

        // 5. pnpm 10 deploy: PublishAsPackageScript generates a `pnpm deploy` Dockerfile that needs
        //    injectWorkspacePackages. Only relevant in publish/deploy mode.
        if (isPublishMode &&
            string.Equals(configuredPm, "pnpm", StringComparison.Ordinal) &&
            memberApps.Any(IsPackageScriptPublish) &&
            PnpmPackageManagerVersion.TryReadMajorVersion(root) >= 10)
        {
            ValidatePnpmDeployConfiguration(root, diagnostics);
        }

        // 5b. Yarn Berry (2+) cannot be published with PublishAsPackageScript yet. The generated
        //     production-dependencies stage runs `yarn install --production`, which Berry rejects (it only
        //     exists in Yarn classic; Berry's equivalent is `yarn workspaces focus --production`), and a PnP
        //     install creates no node_modules for the runtime stage to copy. Fail with a clear message
        //     instead of an image build error. Only relevant in publish/deploy mode.
        if (isPublishMode &&
            string.Equals(configuredPm, "yarn", StringComparison.Ordinal) &&
            memberApps.Any(IsPackageScriptPublish) &&
            IsYarnBerry(root))
        {
            diagnostics.Add(
                $"Workspace root '{root}' uses Yarn Berry (2+), which is not supported with PublishAsPackageScript: " +
                "the generated Dockerfile installs production dependencies with 'yarn install --production', which only Yarn classic supports. " +
                "Use a build-output publish mode (for example PublishAsNodeServer or PublishAsStaticWebsite), or provide your own Dockerfile.");
        }

        // 6. Per-app member-name typo + script existence. WHY name vs dir: the user supplies the package
        //    NAME (used by --filter/--workspace/workspace <name>) but the expander resolves DIRECTORIES,
        //    so we compare against the dir->name map built by WorkspaceMemberDiscovery.
        var memberNames = workspaceInfo.Members
            .Select(m => m.PackageName)
            .ToHashSet(StringComparer.Ordinal);
        var nameToDir = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in workspaceInfo.Members)
        {
            nameToDir[member.PackageName] = member.RelativeDir;
        }

        foreach (var app in memberApps)
        {
            if (!app.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var ctx))
            {
                continue;
            }

            var projectName = ctx.WorkspaceProjectName;
            if (!memberNames.Contains(projectName))
            {
                diagnostics.Add(
                    $"'{projectName}' is not a declared workspace member of '{root}'. " +
                    $"Declared members: {(memberNames.Count == 0 ? "(none)" : string.Join(", ", memberNames.OrderBy(n => n, StringComparer.Ordinal)))}.");
                continue;
            }

            ValidateAppScripts(app, root, nameToDir[projectName], projectName, isPublishMode, diagnostics);
            ValidateBuildDependencies(app, root, projectName, memberNames, nameToDir, isPublishMode, diagnostics);
        }

        ThrowIfAny(workspace.Name, diagnostics);

        // Reaching here means no diagnostics were raised (ThrowIfAny aborts otherwise), so the workspace
        // is validated. Mark it only now — on success — so a failed pass does not suppress a later retry.
        workspace.Annotations.Add(new WorkspaceValidatedAnnotation());
    }

    private static IReadOnlyList<string> ReadDeclaredPatterns(string root, string packageManagerExecutable)
    {
        if (string.Equals(packageManagerExecutable, "pnpm", StringComparison.Ordinal))
        {
            var yamlPath = Path.Combine(root, "pnpm-workspace.yaml");
            return File.Exists(yamlPath) ? PnpmWorkspaceYamlParser.Parse(File.ReadAllText(yamlPath)) : [];
        }

        var packageJsonPath = Path.Combine(root, "package.json");
        return File.Exists(packageJsonPath) ? PackageJsonWorkspacesParser.Parse(File.ReadAllText(packageJsonPath)) : [];
    }

    private static void ValidatePackageManagerConsistency(string root, string configuredPm, List<string> diagnostics)
    {
        var hasNpmLock = File.Exists(Path.Combine(root, "package-lock.json")) ||
                         File.Exists(Path.Combine(root, "npm-shrinkwrap.json"));
        var hasYarnLock = File.Exists(Path.Combine(root, "yarn.lock"));
        var hasPnpmLock = File.Exists(Path.Combine(root, "pnpm-lock.yaml"));
        var hasBunLock = File.Exists(Path.Combine(root, "bun.lock")) ||
                         File.Exists(Path.Combine(root, "bun.lockb"));

        // Collect every lockfile family present at the root. We distinguish two failure shapes:
        //   - Multiple families coexist (e.g. pnpm-lock.yaml + yarn.lock): ambiguous regardless of the
        //     configured package manager. The install/build would behave differently depending on which
        //     lockfile the package manager honors, and the manifest layer would copy the wrong file set.
        //   - Exactly one family is present but it disagrees with the configured package manager.
        var presentLockfilePms = new List<string>();
        if (hasNpmLock)
        {
            presentLockfilePms.Add("npm");
        }
        if (hasYarnLock)
        {
            presentLockfilePms.Add("yarn");
        }
        if (hasPnpmLock)
        {
            presentLockfilePms.Add("pnpm");
        }
        if (hasBunLock)
        {
            presentLockfilePms.Add("bun");
        }

        // Fail only when NONE of the present lockfiles belong to the configured package manager. That is a
        // genuine mismatch: a frozen/reproducible install would have no matching lockfile to honor. Extra
        // lockfiles alongside the matching one are tolerated — the configured PM is explicit (it came from
        // Add<Pm>Workspace) and ignores foreign lockfiles at install time. The extras are still copied into
        // the manifest layer, which is inert but slightly noisy; that is not worth failing the build over.
        if (presentLockfilePms.Count > 0 && !presentLockfilePms.Contains(configuredPm))
        {
            diagnostics.Add(presentLockfilePms.Count == 1
                ? $"Workspace root '{root}' has a {presentLockfilePms[0]} lockfile, but the workspace is configured to use {configuredPm}. " +
                  $"Either call Add{Capitalize(presentLockfilePms[0])}Workspace instead of Add{Capitalize(configuredPm)}Workspace, or remove the {presentLockfilePms[0]} lockfile."
                : $"Workspace root '{root}' has lockfiles for {string.Join(", ", presentLockfilePms)}, but none match the configured package manager {configuredPm}. " +
                  $"Run the {configuredPm} install at the workspace root to produce its lockfile, or switch to the matching Add*Workspace.");
        }

        // pnpm-workspace.yaml is pnpm-specific; its presence under a non-pnpm workspace is a misconfiguration.
        if (File.Exists(Path.Combine(root, "pnpm-workspace.yaml")) && !string.Equals(configuredPm, "pnpm", StringComparison.Ordinal))
        {
            diagnostics.Add(
                $"Workspace root '{root}' contains 'pnpm-workspace.yaml' but the workspace is configured to use {configuredPm}. " +
                "pnpm-workspace.yaml is pnpm-specific; call AddPnpmWorkspace or remove the file.");
        }

        // The corepack packageManager field pins the package manager; honor it as the source of truth.
        var packageManagerField = PnpmPackageManagerField(root);
        if (packageManagerField is not null)
        {
            var declaredPm = packageManagerField.Split('@')[0];
            if (!string.Equals(declaredPm, configuredPm, StringComparison.Ordinal))
            {
                diagnostics.Add(
                    $"Workspace root 'package.json#packageManager' is '{packageManagerField}' but the workspace is configured to use {configuredPm}. " +
                    $"Either call Add{Capitalize(declaredPm)}Workspace instead of Add{Capitalize(configuredPm)}Workspace, or update 'packageManager' in package.json.");
            }
        }
    }

    /// <summary>
    /// Detects Yarn Berry (2+). A corepack <c>packageManager</c> pin such as <c>yarn@4.5.0</c> or
    /// <c>yarn@1.22.22</c> decides when present, because corepack runs exactly that version. Without a usable pin,
    /// falls back to the markers the Yarn workspace defaults use: a <c>.yarnrc.yml</c> file or a <c>.yarn</c>
    /// directory at the root.
    /// </summary>
    /// <remarks>
    /// The pin is checked first because Yarn classic repositories can also have a <c>.yarn</c> directory, for
    /// example <c>.yarn/releases/yarn-1.22.22.cjs</c> written by <c>yarn policies set-version</c>.
    /// </remarks>
    private static bool IsYarnBerry(string root)
    {
        // packageManager shape: "yarn@<semver>[+<hash>]", e.g. "yarn@4.5.0+sha512.abc". Only the major matters.
        if (PnpmPackageManagerField(root) is { } field && field.StartsWith("yarn@", StringComparison.Ordinal))
        {
            var version = field["yarn@".Length..];
            var majorEnd = version.IndexOf('.');
            if (int.TryParse(majorEnd >= 0 ? version[..majorEnd] : version, out var major))
            {
                return major >= 2;
            }
        }

        return File.Exists(Path.Combine(root, ".yarnrc.yml")) || Directory.Exists(Path.Combine(root, ".yarn"));
    }

    private static void ValidatePnpmDeployConfiguration(string root, List<string> diagnostics)
    {
        var pnpmYamlPath = Path.Combine(root, "pnpm-workspace.yaml");
        if (!File.Exists(pnpmYamlPath))
        {
            return;
        }

        var injectWorkspacePackages = PnpmWorkspaceYamlParser.ParseInjectWorkspacePackages(File.ReadAllText(pnpmYamlPath));
        if (injectWorkspacePackages != true)
        {
            diagnostics.Add(
                $"Workspace root '{root}' uses pnpm 10 with PublishAsPackageScript, which generates a Dockerfile using 'pnpm deploy'. " +
                $"Set 'injectWorkspacePackages: true' in '{pnpmYamlPath}' so pnpm can deploy workspace dependencies.");
        }
    }

    private static void ValidateAppScripts(IResource app, string root, string memberDir, string projectName, bool isPublishMode, List<string> diagnostics)
    {
        // Only validate scripts that actually execute in the current mode: the run script is invoked by
        // `aspire run`, while the build/publish scripts are invoked by the generated Dockerfile. Checking
        // a run script during publish (or a build script during run) would be a false positive because
        // that script is never executed in that mode.
        var scriptNames = new List<string>();
        if (!isPublishMode &&
            app.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runScript) && !string.IsNullOrEmpty(runScript.ScriptName))
        {
            scriptNames.Add(runScript.ScriptName);
        }
        if (isPublishMode)
        {
            if (app.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildScript) && !string.IsNullOrEmpty(buildScript.ScriptName))
            {
                scriptNames.Add(buildScript.ScriptName);
            }
            if (app.TryGetLastAnnotation<JavaScriptPublishModeAnnotation>(out var publishMode) &&
                publishMode.Mode == JavaScriptPublishMode.PackageScript &&
                !string.IsNullOrEmpty(publishMode.ScriptName))
            {
                scriptNames.Add(publishMode.ScriptName);
            }
        }

        if (scriptNames.Count == 0)
        {
            return;
        }

        var packageJsonPath = Path.Combine(root, memberDir.Replace('/', Path.DirectorySeparatorChar), "package.json");
        var declaredScripts = ReadScriptNames(packageJsonPath);
        if (declaredScripts is null)
        {
            // The member declares no "scripts" block at all; there is nothing to cross-check against.
            return;
        }

        foreach (var script in scriptNames.Distinct(StringComparer.Ordinal))
        {
            if (!declaredScripts.Contains(script))
            {
                diagnostics.Add(
                    $"Workspace member '{projectName}' references script '{script}' but '{packageJsonPath}' does not declare 'scripts.{script}'. " +
                    $"Declared scripts: {(declaredScripts.Count == 0 ? "(none)" : string.Join(", ", declaredScripts.OrderBy(s => s, StringComparer.Ordinal)))}.");
            }
        }
    }

    /// <summary>
    /// Checks the members declared via <c>WithBuildDependencies</c>/<c>WithBuildDependency</c>. Unknown names are
    /// reported in every mode so a typo surfaces on <c>aspire run</c> instead of only when a Dockerfile build
    /// fails. Script existence is checked in publish mode only, because dependency builds only execute in the
    /// generated Dockerfile.
    /// </summary>
    private static void ValidateBuildDependencies(
        IResource app,
        string root,
        string projectName,
        HashSet<string> memberNames,
        Dictionary<string, string> nameToDir,
        bool isPublishMode,
        List<string> diagnostics)
    {
        if (!app.TryGetAnnotationsOfType<JavaScriptBuildDependencyAnnotation>(out var dependencies))
        {
            return;
        }

        foreach (var dependency in dependencies)
        {
            if (!memberNames.Contains(dependency.WorkspaceProjectName))
            {
                diagnostics.Add(
                    $"Workspace member '{projectName}' declares build dependency '{dependency.WorkspaceProjectName}', which is not a declared workspace member of '{root}'. " +
                    $"Declared members: {(memberNames.Count == 0 ? "(none)" : string.Join(", ", memberNames.OrderBy(n => n, StringComparer.Ordinal)))}.");
                continue;
            }

            if (!isPublishMode)
            {
                continue;
            }

            var script = dependency.ResolveScriptName(app);
            var packageJsonPath = Path.Combine(root, nameToDir[dependency.WorkspaceProjectName].Replace('/', Path.DirectorySeparatorChar), "package.json");
            var declaredScripts = ReadScriptNames(packageJsonPath) ?? [];

            // Unlike the app's own scripts, a dependency with no "scripts" block at all is still an error: the
            // dependency was declared explicitly, and the generated `run <script>` would fail the image build.
            if (!declaredScripts.Contains(script))
            {
                diagnostics.Add(
                    $"Workspace member '{projectName}' declares build dependency '{dependency.WorkspaceProjectName}' with script '{script}', but '{packageJsonPath}' does not declare 'scripts.{script}'. " +
                    $"Declared scripts: {(declaredScripts.Count == 0 ? "(none)" : string.Join(", ", declaredScripts.OrderBy(s => s, StringComparer.Ordinal)))}. " +
                    "Use WithBuildDependency(name, scriptName) to run a different script in this dependency.");
            }
        }
    }

    private static HashSet<string>? ReadScriptNames(string packageJsonPath)
    {
        if (!File.Exists(packageJsonPath))
        {
            return null;
        }
        try
        {
            using var stream = File.OpenRead(packageJsonPath);
            var info = JsonSerializer.Deserialize<PackageJsonScriptsInfo>(stream);
            if (info?.Scripts is null)
            {
                return null;
            }
            return [.. info.Scripts.Keys];
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    // The configured package manager normally comes from JavaScriptPackageManagerAnnotation, but fall back
    // to the workspace resource type so validation still works if the annotation is not yet attached.
    private static string ConfiguredPackageManagerFromType(JavaScriptWorkspaceResource workspace) => workspace switch
    {
        PnpmWorkspaceResource => "pnpm",
        YarnWorkspaceResource => "yarn",
        NpmWorkspaceResource => "npm",
        BunWorkspaceResource => "bun",
        _ => string.Empty,
    };

    private static string? PnpmPackageManagerField(string root)
    {
        var path = Path.Combine(root, "package.json");
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<PackageJsonPackageManagerInfo>(stream)?.PackageManager;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsPackageScriptPublish(IResource app) =>
        app.TryGetLastAnnotation<JavaScriptPublishModeAnnotation>(out var publishMode) &&
        publishMode.Mode == JavaScriptPublishMode.PackageScript;

    private static void ThrowIfAny(string resourceName, List<string> diagnostics)
    {
        if (diagnostics.Count > 0)
        {
            throw new DistributedApplicationException(BuildErrorMessage(resourceName, diagnostics));
        }
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string BuildErrorMessage(string resourceName, List<string> diagnostics)
    {
        var sb = new StringBuilder();
        sb.Append("JavaScript workspace configuration for resource '").Append(resourceName).Append("' is invalid:");
        foreach (var diag in diagnostics)
        {
            sb.AppendLine();
            sb.Append("  - ").Append(diag);
        }
        return sb.ToString();
    }

    private sealed class WorkspaceValidatedAnnotation : IResourceAnnotation;

    private sealed class PackageJsonPackageManagerInfo
    {
        [JsonPropertyName("packageManager")]
        public string? PackageManager { get; set; }
    }

    private sealed class PackageJsonScriptsInfo
    {
        [JsonPropertyName("scripts")]
        public Dictionary<string, object?>? Scripts { get; set; }
    }
}
