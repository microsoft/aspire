// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Aspire.TestUtilities;
using Aspire.Tests.Utils;
using Xunit;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// An isolated workspace in test temporary storage whose projects consume the packed Aspire packages with one pinned
/// .NET SDK.
/// </summary>
/// <remarks>
/// What the workspace's commands download or install stays in the workspace: a NuGet global packages folder of its own
/// (<c>NUGET_PACKAGES</c>), a <c>dotnet</c> home (<c>DOTNET_CLI_HOME</c>, with the global tools and, on Linux and macOS,
/// the NuGet HTTP cache) and an Aspire home (<c>ASPIRE_HOME</c>). Empty <c>Directory.Build.*</c> and
/// <c>Directory.Packages.props</c> files keep MSBuild from importing files above the workspace, <c>global.json</c> selects
/// exactly the test SDK, and <c>NuGet.config</c> restores Aspire packages from the packed packages and everything else
/// from the repository's public feeds. Commands run with the test process's environment, scrubbed of settings that
/// would change which SDK, packages, tools, or build properties they use.
/// </remarks>
internal sealed class AppHostWorkspace : IDisposable
{
    private readonly TemporaryWorkspace _workspace;
    private readonly TestLog _log;
    private readonly ITestOutputHelper _output;
    private readonly ProcessRunner _runner;
    private readonly Dictionary<string, string> _environment;
    private int _propertyQueries;

    private AppHostWorkspace(TemporaryWorkspace workspace, TestLog log, ITestOutputHelper output, TestSdk sdk, PackedPackages packages)
    {
        _workspace = workspace;
        _log = log;
        _output = output;
        _runner = new ProcessRunner(log, output);
        Sdk = sdk;
        Packages = packages;

        // Temporary folders are behind symbolic links on macOS (/var -> /private/var), while processes report physical
        // paths, for example as their working directory. Physical paths throughout let paths compare as strings.
        Root = GetPhysicalPath(workspace.Path);
        NuGetPackagesDirectory = Directory.CreateDirectory(Path.Combine(Root, "nuget")).FullName;
        DotnetCliHomeDirectory = Directory.CreateDirectory(Path.Combine(Root, "dotnet-home")).FullName;
        AspireHomeDirectory = Directory.CreateDirectory(Path.Combine(Root, "aspire-home")).FullName;
        NuGetConfigPath = Path.Combine(Root, "NuGet.config");
        _environment = CreateEnvironment();

        // Empty files end MSBuild's upward search for them, so no file of the user or the repository applies to the
        // workspace's projects, and package versions stay in the project files.
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
        {
            File.WriteAllText(Path.Combine(Root, name), "<Project />\n");
        }

        sdk.WriteGlobalJson(Root);
        WriteNuGetConfig();
        output.WriteLine($"Workspace '{Root}' uses SDK {sdk.Version} from '{sdk.DotnetRoot}' and the packages in '{packages.FeedDirectory}'.");
    }

    /// <summary>
    /// Gets the SDK that the workspace selects.
    /// </summary>
    public TestSdk Sdk { get; }

    /// <summary>
    /// Gets the packed packages that the workspace restores Aspire packages from.
    /// </summary>
    public PackedPackages Packages { get; }

    /// <summary>
    /// Gets the physical path of the workspace.
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// Gets the NuGet global packages folder of the workspace.
    /// </summary>
    public string NuGetPackagesDirectory { get; }

    /// <summary>
    /// Gets the <c>dotnet</c> home of the workspace, which holds the global tool stores.
    /// </summary>
    public string DotnetCliHomeDirectory { get; }

    /// <summary>
    /// Gets the Aspire home of the workspace.
    /// </summary>
    public string AspireHomeDirectory { get; }

    /// <summary>
    /// Gets the NuGet configuration of the workspace.
    /// </summary>
    public string NuGetConfigPath { get; }

    /// <summary>
    /// Creates a workspace in test temporary storage that selects <paramref name="sdk"/> and restores Aspire packages from
    /// <paramref name="packages"/>.
    /// </summary>
    public static AppHostWorkspace Create(ITestOutputHelper output, TestLog log, TestSdk sdk, PackedPackages packages) =>
        new(TemporaryWorkspace.Create(output), log, output, sdk, packages);

    /// <summary>
    /// Writes the AppHost project <paramref name="name"/> in the shape of the current <c>aspire-apphost</c> template
    /// (<c>Microsoft.NET.Sdk</c> with explicit Aspire package references), for the packed Aspire version.
    /// </summary>
    /// <returns>The path of the project file.</returns>
    /// <remarks>
    /// The AppHost is built but never run, so its DCP and Dashboard locations are placeholders. Without them the build
    /// would locate the Aspire CLI bundle that supplies DCP and the Dashboard, and with no Aspire CLI installed set one up
    /// with <c>dnx</c> (the <c>ResolveAspireCliBundlePaths</c> target of Aspire.Hosting.AppHost), which downloads the CLI.
    /// </remarks>
    public string WriteAppHost(string name, string targetFramework)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
        var projectPath = Path.Combine(directory, name + ".csproj");
        File.WriteAllText(projectPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <IsAspireHost>true</IsAspireHost>
                <TargetFramework>{targetFramework}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <UserSecretsId>5d2a3e4f-0c6b-4b8e-9f41-7a1d3c2b6e90</UserSecretsId>
                <!-- Placeholders: this AppHost is built but never run, and without them the build sets up the Aspire CLI bundle. -->
                <DcpDir>$(MSBuildProjectDirectory)/not-run/dcp/</DcpDir>
                <AspireDashboardPath>$(MSBuildProjectDirectory)/not-run/dashboard/Aspire.Dashboard</AspireDashboardPath>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Hosting.AppHost" Version="{Packages.Version}" />
                <PackageReference Include="Aspire.Hosting.Dotnet" Version="{Packages.Version}" />
              </ItemGroup>

            </Project>

            """);
        File.WriteAllText(Path.Combine(directory, "AppHost.cs"), """
            var builder = DistributedApplication.CreateBuilder(args);

            builder.Build().Run();

            """);
        return projectPath;
    }

    /// <summary>
    /// Runs the workspace's <c>dotnet</c> executable in the workspace, with the workspace's environment.
    /// </summary>
    public Task<ProcessResult> RunDotnetAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        _runner.RunAsync(Sdk.DotnetExecutablePath, arguments, Root, _environment, timeout, cancellationToken);

    /// <summary>
    /// Evaluates <paramref name="projectPath"/> without restoring or building it, and returns the values of the properties
    /// <paramref name="names"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetPropertiesAsync(string projectPath, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        // -getResultOutputFile writes the values as UTF-8 to a file, independent of the console's encoding:
        //   { "Properties": { "TargetPath": "/w/AppHost/bin/Debug/net10.0/AppHost.dll", "NETCoreSdkVersion": "10.0.405" } }
        // For a single property it writes the plain value instead.
        var resultPath = _log.GetPath($"properties-{Interlocked.Increment(ref _propertyQueries)}.json");
        var result = await RunDotnetAsync(
            ["msbuild", projectPath, "-nologo", .. names.Select(static name => $"-getProperty:{name}"), $"-getResultOutputFile:{resultPath}"],
            TimeSpan.FromMinutes(2),
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || !File.Exists(resultPath))
        {
            throw new InvalidOperationException($"Evaluating '{projectPath}' failed:{Environment.NewLine}{result.Describe()}");
        }

        var content = await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false);
        if (names.Count == 1)
        {
            return new Dictionary<string, string> { [names[0]] = content.TrimEnd('\r', '\n') };
        }

        var properties = JsonNode.Parse(content)?["Properties"]?.AsObject()
            ?? throw new InvalidDataException($"'{resultPath}' has no properties: {content}");
        return properties.ToDictionary(static property => property.Key, static property => property.Value?.GetValue<string>() ?? string.Empty);
    }

    /// <summary>
    /// Keeps the workspace for diagnosis after a failure: copies it into the log folder (without the NuGet packages and
    /// HTTP cache and build outputs) and, outside CI, keeps the workspace itself too. Best effort: a failure to copy is
    /// reported in the test output and does not replace the test's own failure.
    /// </summary>
    public void CaptureForDiagnosis()
    {
        if (!PlatformDetection.IsRunningOnCI)
        {
            _workspace.Preserve();
        }

        try
        {
            var copy = _log.CaptureWorkspace(Root, [NuGetPackagesDirectory, Path.Combine(DotnetCliHomeDirectory, ".local")]);
            _output.WriteLine($"Copied the workspace to '{copy}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"Could not copy the workspace '{Root}' into the log folder: {ex.Message}");
        }
    }

    public void Dispose() => _workspace.Dispose();

    // Variables of the test process that would change which SDK, packages, tools, or build properties the workspace's
    // commands use, or where they write: the MSBuild locations of the repository's SDK that `dotnet test` sets, .NET host
    // and CLI settings (DOTNET_*, COREHOST_*), NuGet and restore settings (NUGET_*, and properties such as NuGetPackageRoot,
    // RestoreSources, and RestorePackagesPath, which NuGet prefers to NUGET_PACKAGES), Aspire settings, and other names
    // that MSBuild reads as properties (environment variables become MSBuild properties): AspireDotnetWatchToolsDir,
    // DcpDir, Configuration and Platform, and the output folders, which would move project.assets.json and the build
    // outputs out of the workspace.
    private static bool IsScrubbed(string name) =>
        name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("COREHOST_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("NuGet", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Aspire", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("AppHost__", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Dcp", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DEBUG_SESSION_", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Configuration", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Platform", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("IntermediateOutputPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ProjectAssetsFile", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BaseOutputPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("OutputPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("OutDir", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ArtifactsPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase);

    private static string GetPhysicalPath(string directory)
    {
        var path = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(path)!;
        var physical = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            physical = Path.Combine(physical, segment);
            if (new DirectoryInfo(physical).ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                physical = target.FullName;
            }
        }

        return physical;
    }

    private Dictionary<string, string> CreateEnvironment()
    {
        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            if (!IsScrubbed(name))
            {
                environment[name] = (string?)variable.Value;
            }
        }

        // DOTNET_ROOT and PATH select the test SDK's installation; first-run messages and telemetry are off.
        Sdk.ApplyTo(environment);
        environment["NUGET_PACKAGES"] = NuGetPackagesDirectory;
        environment["DOTNET_CLI_HOME"] = DotnetCliHomeDirectory;
        environment["ASPIRE_HOME"] = AspireHomeDirectory;
        // A fresh dotnet home would otherwise get an HTTPS development certificate (with a keychain prompt on macOS), the
        // first run of a global tool would edit the user's shell profile, and the SDK would download workload
        // advertising manifests in the background.
        environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        // Plain output in the logs, and no MSBuild node, MSBuild server or compiler server that outlives a command and
        // keeps files of the workspace open.
        environment["MSBUILDTERMINALLOGGER"] = "false";
        environment["MSBUILDDISABLENODEREUSE"] = "1";
        environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        environment["UseSharedCompilation"] = "false";

        return environment
            .Where(static variable => variable.Value is not null)
            .ToDictionary(static variable => variable.Key, static variable => variable.Value!, environment.Comparer);
    }

    // tests/Shared/nuget-with-package-source-mapping.config takes the folder of the packed packages from an environment
    // variable; the workspace's copy names the folder itself, so that the captured workspace shows it:
    //   <packageSources>
    //     <clear />
    //     <add key="built-local" value="%BUILT_NUGETS_PATH%" />
    //     <add key="dotnet-public" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json" />
    //   </packageSources>
    //   <packageSourceMapping>
    //     <packageSource key="built-local"><package pattern="Aspire*" /></packageSource>
    //     <packageSource key="dotnet-public"><package pattern="*" /></packageSource>
    //   </packageSourceMapping>
    private void WriteNuGetConfig()
    {
        var template = Path.Combine(AppContext.BaseDirectory, "testassets", "nuget-with-package-source-mapping.config");
        var config = XDocument.Load(template);
        var localSource = config.Root?.Element("packageSources")?.Elements("add")
            .SingleOrDefault(static source => (string?)source.Attribute("key") == "built-local")
            ?? throw new InvalidDataException($"'{template}' has no 'built-local' package source.");
        localSource.SetAttributeValue("value", Packages.FeedDirectory);
        config.Save(NuGetConfigPath);
    }
}
