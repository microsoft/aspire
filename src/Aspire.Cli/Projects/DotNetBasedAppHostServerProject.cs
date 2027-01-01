// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Aspire.Cli.Configuration;
using Aspire.Cli.Documentation;
using Aspire.Cli.DotNet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Processes;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Projects;

/// <summary>
/// AppHost server project for local Aspire development that uses the .NET SDK to build.
/// Uses project references to the local Aspire repository (ASPIRE_REPO_ROOT).
/// </summary>
internal sealed class DotNetBasedAppHostServerProject : IAppHostServerProject
{
    private const string ProjectHashFileName = ".projecthash";
    private const string AppsFolder = "hosts";

    /// <summary>
    /// Bump when the scaffold's shape changes in a way that requires a rewrite even though the
    /// generated content for a given input would hash the same as a previously-cached scaffold.
    /// </summary>
    private const int ScaffoldSchemaVersion = 1;
    public const string ProjectFileName = "AppHostServer.csproj";
    private const string ProjectDllName = "AppHostServer.dll";
    internal const string TargetFramework = "net10.0";
    public const string BuildFolder = "build";
    private const string AssemblyName = "AppHostServer";

    private readonly string _projectModelPath;
    private readonly string _appPath;
    private readonly string _socketPath;
    private readonly string _userSecretsId;
    private readonly string _repoRoot;
    private readonly IDotNetCliRunner _dotNetCliRunner;
    private readonly IPackagingService _packagingService;
    private readonly IChildProcessFactory _childProcessFactory;
    private readonly IEnvironment _environment;
    private readonly ILogger _logger;
    private readonly string? _logFilePath;
    private readonly string? _restoreRootConfigDirectory;

    public DotNetBasedAppHostServerProject(
        string appPath,
        string socketPath,
        string repoRoot,
        IDotNetCliRunner dotNetCliRunner,
        IPackagingService packagingService,
        IChildProcessFactory childProcessFactory,
        IEnvironment environment,
        ILogger<DotNetBasedAppHostServerProject> logger,
        string? projectModelPath = null,
        string? logFilePath = null,
        string? restoreRootConfigDirectory = null)
    {
        (_appPath, var pathHash) = GetAppPathIdentity(appPath);
        _socketPath = socketPath;
        _repoRoot = Path.GetFullPath(repoRoot) + Path.DirectorySeparatorChar;
        _dotNetCliRunner = dotNetCliRunner;
        _packagingService = packagingService;
        _childProcessFactory = childProcessFactory;
        _environment = environment;
        _logger = logger;
        _logFilePath = logFilePath;
        _restoreRootConfigDirectory = restoreRootConfigDirectory is not null ? Path.GetFullPath(restoreRootConfigDirectory) : null;

        _projectModelPath = projectModelPath ?? GetDefaultProjectModelPath(pathHash);

        // Create a stable UserSecretsId based on the app path hash
        _userSecretsId = new Guid(pathHash[..16]).ToString();

        Directory.CreateDirectory(_projectModelPath);
    }

    /// <inheritdoc />
    public string AppDirectoryPath => _appPath;

    public string ProjectModelPath => _projectModelPath;
    public string UserSecretsId => _userSecretsId;
    public string BuildPath => Path.Combine(_projectModelPath, BuildFolder);

    internal string? LogFilePath => _logFilePath;

    /// <summary>
    /// Gets the full path to the AppHost server project file.
    /// </summary>
    public string GetProjectFilePath() => Path.Combine(_projectModelPath, ProjectFileName);

    internal static string GetDefaultInstanceIdentifier(string appPath)
    {
        var (_, pathHash) = GetAppPathIdentity(appPath);

        return Path.Combine(GetDefaultProjectModelPath(pathHash), ProjectFileName);
    }

    private static (string AppPath, byte[] Hash) GetAppPathIdentity(string appPath)
    {
        appPath = new Uri(Path.GetFullPath(appPath)).LocalPath;
        appPath = OperatingSystem.IsWindows() ? appPath.ToLowerInvariant() : appPath;

        // Keep the existing identity so discovery finds servers started by earlier CLIs.
        return (appPath, SHA256.HashData(Encoding.UTF8.GetBytes(appPath)));
    }

    private static string GetDefaultProjectModelPath(byte[] pathHash)
    {
        var pathDir = Convert.ToHexString(pathHash)[..12].ToLowerInvariant();

        return Path.Combine(CliPathHelper.GetAspireHomeDirectory(), AppsFolder, pathDir);
    }

    private string GetProjectHash()
    {
        var hashFilePath = Path.Combine(_projectModelPath, ProjectHashFileName);

        if (File.Exists(hashFilePath))
        {
            return File.ReadAllText(hashFilePath);
        }

        return string.Empty;
    }

    private void SaveProjectHash(string hash)
    {
        var hashFilePath = Path.Combine(_projectModelPath, ProjectHashFileName);
        File.WriteAllText(hashFilePath, hash);
    }

    /// <summary>
    /// Creates the project .csproj content using project references to the local Aspire repository.
    /// </summary>
    private CSharpProjectFile CreateProjectFile(IEnumerable<IntegrationReference> integrations)
    {
        // Determine OS/architecture for DCP package name
        var (buildOs, buildArch) = GetBuildPlatform(_environment);
        var dcpPackageName = $"microsoft.developercontrolplane.{buildOs}-{buildArch}";
        var dcpVersion = GetDcpVersionFromRepo(_repoRoot, buildOs, buildArch);

        var projectFile = new CSharpProjectFile();
        projectFile.AddProperty("OutputType", "exe");
        projectFile.AddProperty("TargetFramework", TargetFramework);
        projectFile.AddProperty("AssemblyName", AssemblyName);
        projectFile.AddProperty("OutDir", BuildFolder);
        // Integrations can copy C# sources (for example Blazor's file-based Gateway.cs) into the output.
        // They are build artifacts, not AppHost server sources, and must stay out of subsequent builds.
        projectFile.AddProperty("DefaultItemExcludes", $"$(DefaultItemExcludes);{BuildFolder}/**");
        projectFile.AddProperty("UserSecretsId", _userSecretsId);
        projectFile.AddProperty("IsAspireHost", "true");
        projectFile.AddProperty("IsPublishable", "false");
        projectFile.AddProperty("SelfContained", "false");
        projectFile.AddProperty("ImplicitUsings", "enable");
        projectFile.AddProperty("Nullable", "enable");
        projectFile.AddProperty("WarningLevel", "0");
        projectFile.AddProperty("EnableNETAnalyzers", "false");
        projectFile.AddProperty("EnableRoslynAnalyzers", "false");
        projectFile.AddProperty("RunAnalyzers", "false");
        projectFile.AddProperty("NoWarn", "$(NoWarn);1701;1702;1591;CS8019;CS1591;CS1573;CS0168;CS0219;CS8618;CS8625;CS1998;CS1999");
        projectFile.AddProperty("RepoRoot", _repoRoot);
        projectFile.AddProperty("SkipValidateAspireHostProjectResources", "true");
        projectFile.AddProperty("SkipAddAspireDefaultReferences", "true");
        projectFile.AddProperty("SkipAspireIntegrationAnalyzersReference", "true");
        projectFile.AddProperty("AspireHostingSDKVersion", "42.42.42");
        projectFile.AddProperty("DcpDir", $"$([MSBuild]::EnsureTrailingSlash('$(NuGetPackageRoot)')){dcpPackageName}/{dcpVersion}/tools/");
        projectFile.AddProperty("AspireDashboardDir", $"{_repoRoot}artifacts/bin/Aspire.Dashboard/Debug/net11.0/");
        // The .NET watch layout that Aspire.Hosting.Dotnet's build creates in the repository, per build configuration
        // (see Directory.Build.props); Debug, like the Dashboard path above.
        projectFile.AddProperty("AspireDotnetWatchToolsDir", $"{_repoRoot}artifacts/obj/Aspire.Hosting.Dotnet/Debug/dotnet-watch/");
        projectFile.AddProperty("AspireDotnetWatchHostDir", $"{_repoRoot}artifacts/obj/Aspire.Hosting.Dotnet/Debug/dotnet-watch-host/");
        projectFile.PackageReferences.Add(new CSharpPackageReference("StreamJsonRpc"));
        projectFile.PackageReferences.Add(new CSharpPackageReference("Google.Protobuf"));

        // Add project references for Aspire.Hosting.* packages, NuGet for others
        var addedProjects = new HashSet<string>(StringComparers.FileSystemPath);
        projectFile.AddIntegrationReferences(
            integrations.Where(static integration => integration.Source is not IntegrationSource.Npm),
            _repoRoot,
            isAspireProjectResource: false,
            addedProjectPaths: addedProjects,
            packageVersionAttributeName: CSharpPackageReference.VersionOverrideAttributeName);

        // Aspire configuration synthesizes the base Aspire.Hosting reference and ignores configured
        // replacements. Add it defensively for direct callers that omit the base; path de-duplication
        // handles the normal synthesized reference.
        projectFile.AddRepositoryProjectReferenceIfExists(
            _repoRoot,
            "Aspire.Hosting",
            isAspireProjectResource: false,
            addedProjectPaths: addedProjects);

        // Add imports for in-repo AppHost building
        var appHostInTargets = Path.Combine(_repoRoot, "src", "Aspire.Hosting.AppHost", "build", "Aspire.Hosting.AppHost.in.targets");
        var sdkInTargets = Path.Combine(_repoRoot, "src", "Aspire.AppHost.Sdk", "SDK", "Sdk.in.targets");

        if (File.Exists(appHostInTargets))
        {
            projectFile.Imports.Add(new CSharpProjectImport(appHostInTargets));
        }
        if (File.Exists(sdkInTargets))
        {
            projectFile.Imports.Add(new CSharpProjectImport(sdkInTargets));
        }

        // The Aspire.Hosting.Dotnet package's buildTransitive targets record the .NET watch layout set above on the server.
        var dotnetTargets = Path.Combine(_repoRoot, "src", "Aspire.Hosting.Dotnet", "build", "Aspire.Hosting.Dotnet.targets");
        if (File.Exists(dotnetTargets))
        {
            projectFile.Imports.Add(new CSharpProjectImport(dotnetTargets));
        }

        // The Dashboard is a standalone net11 process and isn't loaded by the net10 AppHost scanner.
        projectFile.AddRepositoryProjectReferenceIfExists(
            _repoRoot,
            "Aspire.Hosting.RemoteHost",
            isAspireProjectResource: false);

        // Disable Aspire SDK code generation
        projectFile.Targets.Add(new XElement("Target", new XAttribute("Name", "_CSharpWriteHostProjectMetadataSources")));
        projectFile.Targets.Add(new XElement("Target", new XAttribute("Name", "_CSharpWriteProjectMetadataSources")));

        return projectFile;
    }

    /// <summary>
    /// Scaffolds the project files.
    /// </summary>
    public async Task<(string ProjectPath, string? ChannelName)> CreateProjectFilesAsync(
        IEnumerable<IntegrationReference> integrations,
        string? requestedChannel = null,
        string? packageSourceOverride = null,
        CancellationToken cancellationToken = default)
    {
        // Create Program.cs
        var programCs = """
            await Aspire.Hosting.RemoteHost.RemoteHostServer.RunAsync(args);
            """;

        // Create appsettings.json with ATS assemblies
        var atsAssemblies = new List<string> { "Aspire.Hosting" };
        foreach (var integration in integrations)
        {
            // Skip SDK-only packages that don't produce runtime assemblies
            if (integration.Name.Equals("Aspire.Hosting.AppHost", StringComparison.OrdinalIgnoreCase) ||
                integration.Name.StartsWith("Aspire.AppHost.Sdk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Only NuGet packages and local .NET project references contribute assemblies the
            // server will load via CLR reflection. Non-.NET integration hosts (npm, future pip,
            // etc.) are listed under IntegrationHosts and spawned as separate processes.
            if (integration.Source != IntegrationSource.Nuget && integration.Source != IntegrationSource.Project)
            {
                continue;
            }

            if (!atsAssemblies.Contains(integration.Name, StringComparer.OrdinalIgnoreCase))
            {
                atsAssemblies.Add(integration.Name);
            }
        }

        var appSettingsJson = AppHostServerAppSettingsWriter.Generate(atsAssemblies, integrations);

        // Handle NuGet config and channel resolution
        string? channelName = null;

        var userNugetConfig = _restoreRootConfigDirectory is null ? await FindNuGetConfigAsync(_appPath, cancellationToken) : null;
        var nugetConfigContent = userNugetConfig is not null
            ? File.ReadAllText(userNugetConfig)
            : null;

        var configuredChannelName = requestedChannel
            ?? AspireConfigFile.Load(_appPath)?.Channel
            ?? AspireJsonConfiguration.Load(_appPath)?.Channel;

        // Resolve channel sources and add them via RestoreAdditionalProjectSources
        // This is additive — it preserves the user's nuget.config and adds channel-specific sources
        var channelSources = new List<string>();
        var channels = await _packagingService.GetChannelsAsync(cancellationToken, configuredChannelName);
        var matchedChannels = !string.IsNullOrEmpty(configuredChannelName)
            ? channels.Where(c => string.Equals(c.Name, configuredChannelName, StringComparisons.ChannelName))
            : channels.Where(c => c.Type == PackageChannelType.Explicit);

        foreach (var ch in matchedChannels)
        {
            channelName ??= ch.Name;
            if (ch.Mappings is not null)
            {
                foreach (var mapping in ch.Mappings)
                {
                    if (!channelSources.Contains(mapping.Source, StringComparer.OrdinalIgnoreCase))
                    {
                        channelSources.Add(mapping.Source);
                    }
                }
            }
        }

        // Thread an explicit `--source` override into the restore sources so the dogfood
        // `aspire new --source <pr-hive>` flow is honored in dev mode (in-repo). Prepending
        // makes the override the first source NuGet evaluates, which matters when the same
        // Aspire package version exists in both the hive and a channel feed. Note: unlike
        // PrebuiltAppHostServer this path does not emit Package Source Mappings, so NuGet
        // may still consult other sources if the override does not satisfy a request — the
        // override is best-effort here, sufficient for the in-repo developer scenario where
        // most Aspire.* dependencies come from ProjectReference, not PackageReference.
        if (!string.IsNullOrWhiteSpace(packageSourceOverride) &&
            !channelSources.Contains(packageSourceOverride, StringComparer.OrdinalIgnoreCase))
        {
            channelSources.Insert(0, packageSourceOverride);
        }

        // Create the project file
        var projectFile = CreateProjectFile(integrations);

        if (_restoreRootConfigDirectory is not null)
        {
            // Read configs in their original hierarchy so relative feeds and inherited settings
            // retain their meaning even though the scanner project is generated elsewhere.
            projectFile.AddProperty("RestoreRootConfigDirectory", _restoreRootConfigDirectory);
        }

        // Add channel sources to the project
        if (channelSources.Count > 0)
        {
            var sourceList = string.Join(";", channelSources);
            projectFile.AddProperty("RestoreAdditionalProjectSources", sourceList);
        }

        // Add appsettings.json to output
        projectFile.NoneItems.Add(new CSharpNoneItem("appsettings.json", CopyToOutputDirectory: "PreserveNewest"));

        // Create Directory.Packages.props to enable central package management
        // This ensures transitive dependencies use versions from the repo's Directory.Packages.props
        var repoDirectoryPackagesProps = Path.Combine(_repoRoot, "Directory.Packages.props");

        var directoryPackagesProps = $"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <Import Project="{repoDirectoryPackagesProps}" />
            </Project>
            """;

        var projectFileName = Path.Combine(_projectModelPath, ProjectFileName);
        var doc = projectFile.ToXDocument();

        // Log the full project XML for debugging
        _logger.LogTrace("Generated AppHostServer project file:\n{ProjectXml}", doc.ToString());

        // Every file this method owns, keyed by name relative to _projectModelPath. Writing the
        // scaffold wipes obj/, so the whole set is fingerprinted together and rewritten only when
        // something actually changed. Directory.Build.props/targets are deliberately empty: they
        // stop MSBuild walking up into the repo's Arcade infrastructure, which rewrites project
        // reference paths and breaks resolution from this directory.
        var scaffold = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Program.cs"] = programCs,
            ["appsettings.json"] = appSettingsJson,
            ["Directory.Packages.props"] = directoryPackagesProps,
            ["Directory.Build.props"] = "<Project />",
            ["Directory.Build.targets"] = "<Project />",
            [ProjectFileName] = doc.ToString(),
        };

        // nuget.config is copied from the user's config rather than generated, so its *content*
        // participates in the fingerprint. When the user's config disappears the key is absent,
        // which both busts the hash and drives deletion of the stale copy below.
        if (nugetConfigContent is not null)
        {
            scaffold["nuget.config"] = nugetConfigContent;
        }

        if (TryReuseScaffold(scaffold))
        {
            _logger.LogDebug("AppHostServer scaffold is up to date; preserving restore artifacts in {ProjectModelPath}", _projectModelPath);
            return (projectFileName, channelName);
        }

        WriteScaffold(scaffold, doc);

        return (projectFileName, channelName);
    }

    /// <summary>
    /// Determines whether the on-disk scaffold already matches <paramref name="scaffold"/> and is
    /// backed by a usable NuGet restore, in which case it can be left alone.
    /// </summary>
    /// <remarks>
    /// Rewriting the scaffold deletes obj/, which discards project.assets.json and the generated
    /// nuget.g.props/targets. That forces a full restore and a full project-reference graph walk on
    /// the next build. Doing that on every launch dominated in-repo polyglot startup, so the
    /// destructive path is now taken only when the generated content actually changes.
    ///
    /// This deliberately does not attempt to detect changes to the repo sources this project
    /// references. <c>BuildAsync</c> still runs on every launch, so MSBuild's own incremental
    /// build remains the source of truth for those; skipping the scaffold only preserves the
    /// restore output that describes an unchanged project.
    /// </remarks>
    private bool TryReuseScaffold(Dictionary<string, string> scaffold)
    {
        var fingerprint = ComputeScaffoldFingerprint(scaffold);

        if (!string.Equals(GetProjectHash(), fingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        // A matching fingerprint only says the *inputs* are unchanged. The outputs still have to be
        // present: a half-written scaffold or a hand-deleted file would otherwise be cached forever.
        foreach (var fileName in scaffold.Keys)
        {
            if (!File.Exists(Path.Combine(_projectModelPath, fileName)))
            {
                return false;
            }
        }

        // Preserving obj/ is the entire point of the cache, so there has to be something worth
        // preserving. Without project.assets.json the next build would restore from scratch anyway,
        // and an interrupted restore can leave obj/ populated but unusable.
        if (!File.Exists(Path.Combine(_projectModelPath, "obj", "project.assets.json")))
        {
            return false;
        }

        return true;
    }

    private void WriteScaffold(Dictionary<string, string> scaffold, XDocument projectDocument)
    {
        // Clean obj folder to ensure fresh NuGet restore
        var objPath = Path.Combine(_projectModelPath, "obj");
        if (Directory.Exists(objPath))
        {
            try
            {
                Directory.Delete(objPath, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to delete obj folder at {ObjPath}", objPath);
            }
        }

        foreach (var (fileName, content) in scaffold)
        {
            // The csproj is written through XDocument.Save so it keeps its XML declaration;
            // the dictionary holds only the declaration-less string form used for hashing.
            if (string.Equals(fileName, ProjectFileName, StringComparison.Ordinal))
            {
                continue;
            }

            File.WriteAllText(Path.Combine(_projectModelPath, fileName), content);
        }

        projectDocument.Save(Path.Combine(_projectModelPath, ProjectFileName));

        // The user's nuget.config can be removed between launches. Leaving our copy behind would
        // keep feeding the build sources the user has deleted.
        if (!scaffold.ContainsKey("nuget.config"))
        {
            var staleNugetConfig = Path.Combine(_projectModelPath, "nuget.config");
            if (File.Exists(staleNugetConfig))
            {
                File.Delete(staleNugetConfig);
            }
        }

        // Persisted last so an interrupted write can never be mistaken for a complete scaffold.
        SaveProjectHash(ComputeScaffoldFingerprint(scaffold));
    }

    private static string ComputeScaffoldFingerprint(Dictionary<string, string> scaffold)
    {
        var builder = new StringBuilder();

        foreach (var fileName in scaffold.Keys.Order(StringComparer.Ordinal))
        {
            // The NUL separators keep file boundaries unambiguous: without them a rename that
            // shifts content across the boundary could hash identically.
            builder.Append(fileName).Append('\0').Append(scaffold[fileName]).Append('\0');
        }

        return SourceContentFingerprint.Compute(builder.ToString(), ScaffoldSchemaVersion);
    }

    /// <summary>
    /// Restores and builds the project.
    /// </summary>
    public async Task<(bool Success, OutputCollector Output)> BuildAsync(CancellationToken cancellationToken = default)
    {
        var outputCollector = new OutputCollector();
        var projectFile = new FileInfo(Path.Combine(_projectModelPath, ProjectFileName));

        var options = new DotNetCliOptions
        {
            NoAutoResponse = true,
            StandardOutputCallback = outputCollector.AppendOutput,
            StandardErrorCallback = outputCollector.AppendError
        };

        var exitCode = await _dotNetCliRunner.BuildAsync(projectFile, noRestore: false, options, cancellationToken);

        return (exitCode == 0, outputCollector);
    }

    /// <inheritdoc />
    public async Task<AppHostServerPrepareResult> PrepareAsync(
        string sdkVersion,
        IEnumerable<IntegrationReference> integrations,
        string? requestedChannel = null,
        string? packageSourceOverride = null,
        string? packageSourceOverridePattern = null,
        CancellationToken cancellationToken = default)
    {
        _ = packageSourceOverridePattern;

        var (_, channelName) = await CreateProjectFilesAsync(
            integrations,
            requestedChannel,
            packageSourceOverride,
            cancellationToken);
        var (buildSuccess, buildOutput) = await BuildAsync(cancellationToken);

        if (!buildSuccess)
        {
            return new AppHostServerPrepareResult(
                Success: false,
                Output: buildOutput,
                ChannelName: channelName,
                NeedsCodeGeneration: false);
        }

        return new AppHostServerPrepareResult(
            Success: true,
            Output: buildOutput,
            ChannelName: channelName,
            NeedsCodeGeneration: true);
    }

    /// <inheritdoc />
    public string GetInstanceIdentifier() => GetProjectFilePath();

    /// <inheritdoc />
    public async Task<AppHostServerRunResult> RunAsync(
        int hostPid,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string[]? additionalArgs,
        bool debug,
        AppHostServerRunControl? runControl)
    {
        var assemblyPath = Path.Combine(BuildPath, ProjectDllName);
        var dotnetExe = _environment.IsWindows() ? "dotnet.exe" : "dotnet";

        // Only the command line, working directory and environment of this ProcessStartInfo reach the
        // child; CliChildProcessFactory derives the launch mode (stdio, console, job) from the
        // DotNetCliOptions below so every child is spawned the same way.
        var startInfo = new ProcessStartInfo(dotnetExe)
        {
            WorkingDirectory = _projectModelPath,
            WindowStyle = ProcessWindowStyle.Minimized,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(assemblyPath);

        if (additionalArgs is { Length: > 0 })
        {
            startInfo.ArgumentList.Add("--");
            foreach (var arg in additionalArgs)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }

        startInfo.Environment["REMOTE_APP_HOST_SOCKET_PATH"] = _socketPath;
        startInfo.Environment[KnownConfigNames.CliLogFilePath] = _logFilePath;

        // Stamp the launching CLI (hostPid) as the parent under both the RemoteHost and generic CLI
        // key pairs. Resolve the start time once and pair it with the PID so the RemoteHost orphan
        // detector verifies both and does not keep the server alive against a recycled PID.
        var hostStartedUnix = ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(hostPid);
        OrphanDetectionEnvironment.Apply(startInfo.Environment, hostPid, hostStartedUnix, KnownConfigNames.RemoteAppHostProcessId, KnownConfigNames.RemoteAppHostProcessStarted);
        OrphanDetectionEnvironment.Apply(startInfo.Environment, hostPid, hostStartedUnix, KnownConfigNames.CliProcessId, KnownConfigNames.CliProcessStarted);

        // Dev mode uses debug builds which require Development environment
        // for the dashboard to resolve static web assets correctly
        startInfo.Environment[KnownAspNetCoreConfigNames.Environment] = "Development";

        // Wire WithTerminal() for guest/polyglot AppHosts running from the repo. The
        // generated AppHostServer references Aspire.Hosting from the repo and DCP resolves
        // the terminal host via ASPIRE_TERMINAL_HOST_PATH or assembly metadata. No per-RID
        // NuGet stamps the metadata path today, so without this env var the AppHostServer
        // would always resolve to <unresolved-aspire-terminalhost> in repo mode.
        // Mirrors the same injection that DotNetAppHostProject performs for .NET AppHosts.
        // Skipped when the caller pre-populates the path so a user-side override always wins.
        if (BundleDiscovery.TryGetRepoLocalTerminalHostPath(_repoRoot) is { } terminalHostPath
            && !ContainsKey(environmentVariables, BundleDiscovery.TerminalHostPathEnvVar)
            && !startInfo.Environment.ContainsKey(BundleDiscovery.TerminalHostPathEnvVar))
        {
            startInfo.Environment[BundleDiscovery.TerminalHostPathEnvVar] = terminalHostPath;
            if (!ContainsKey(environmentVariables, BundleDiscovery.TerminalHostInvocationArgsEnvVar)
                && !startInfo.Environment.ContainsKey(BundleDiscovery.TerminalHostInvocationArgsEnvVar))
            {
                startInfo.Environment[BundleDiscovery.TerminalHostInvocationArgsEnvVar] = string.Empty;
            }
        }

        if (environmentVariables is not null)
        {
            foreach (var (key, value) in environmentVariables)
            {
                startInfo.Environment[key] = value;
            }
        }

        if (debug)
        {
            startInfo.Environment[KnownConfigNames.AspireLogLevel] = "Debug";
            _logger.LogDebug("Enabling debug logging for AppHostServer");
        }

        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        var outputCollector = new OutputCollector();

        // The execution local is forward-referenced by the log callbacks so they can read the
        // child's pid per line. ChildProcessOptions.StandardOutputCallback is Action<string>
        // (line only), but the AppHost wants the pid in each trace line (#16729). ChildProcess
        // publishes the child pid before it starts stdout/stderr pumps so immediate output can read
        // ProcessId.
        IChildProcess execution = null!;

        void OnStdout(string line)
        {
            _logger.LogDebug("AppHostServer({ProcessId}) stdout: {Line}", execution.ProcessId, line);
            outputCollector.AppendOutput(line);
        }

        void OnStderr(string line)
        {
            _logger.LogDebug("AppHostServer({ProcessId}) stderr: {Line}", execution.ProcessId, line);
            outputCollector.AppendError(line);
        }

        var options = new ChildProcessOptions
        {
            StandardOutputCallback = OnStdout,
            StandardErrorCallback = OnStderr,
            IsolateConsole = runControl?.IsolateConsole ?? false,
            KillOnParentExit = runControl?.KillOnParentExit ?? false,
            Lifetime = ChildProcessLifetime.AppHost,
            // The graceful ladder always tree-kills on escalation; this fallback only matters when
            // graceful services were not wired (non-Run callers), where it preserves the old session
            // behavior of force-killing the tree on Unix but only the root on Windows.
            KillEntireProcessTreeOnCancel = !_environment.IsWindows(),
        }.WithGracefulShutdown(runControl?.GracefulShutdownSignaler, runControl?.ShutdownService);

        execution = _childProcessFactory.Create(startInfo, options);

        try
        {
            await execution.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await execution.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new AppHostServerRunResult(_socketPath, outputCollector, execution);
    }

    private async Task<string?> FindNuGetConfigAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            var (exitCode, configPaths) = await _dotNetCliRunner.GetNuGetConfigPathsAsync(
                new DirectoryInfo(workingDirectory),
                new DotNetCliOptions(),
                cancellationToken);

            if (exitCode != 0)
            {
                return null;
            }

            var workingDirFullPath = Path.GetFullPath(workingDirectory);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var globalNuGetPath = Path.Combine(userProfile, ".nuget");

            foreach (var configPath in configPaths)
            {
                if (File.Exists(configPath))
                {
                    var configFullPath = Path.GetFullPath(configPath);
                    var configDir = Path.GetDirectoryName(configFullPath);

                    if (configDir is not null &&
                        !configDir.StartsWith(globalNuGetPath, StringComparison.OrdinalIgnoreCase) &&
                        (workingDirFullPath.StartsWith(configDir, StringComparison.OrdinalIgnoreCase) ||
                         configDir.StartsWith(workingDirFullPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        return configFullPath;
                    }
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    internal static (string Os, string Arch) GetBuildPlatform(IEnvironment environment)
    {
        var os = environment.IsLinux() ? "linux"
            : environment.IsMacOS() ? "darwin"
            : "windows";

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X86 => "386",
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            _ => "amd64"
        };

        return (os, arch);
    }

    internal static string GetDcpVersionFromRepo(string repoRoot, string buildOs, string buildArch)
    {
        const string fallbackVersion = "0.21.1";

        try
        {
            var versionsPropsPath = Path.Combine(repoRoot, "eng", "Versions.props");
            if (!File.Exists(versionsPropsPath))
            {
                return fallbackVersion;
            }

            var doc = XDocument.Load(versionsPropsPath);

            var propertyName = $"MicrosoftDeveloperControlPlane{buildOs}{buildArch}Version";

            var version = doc.Descendants(propertyName).FirstOrDefault()?.Value;
            return version ?? fallbackVersion;
        }
        catch
        {
            return fallbackVersion;
        }
    }

    private static bool ContainsKey(IReadOnlyDictionary<string, string>? env, string key)
    {
        return env is not null && env.ContainsKey(key);
    }
}
