// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Aspire.Hosting;

/// <summary>
/// Options for configuring the behavior of <see cref="DistributedApplication.CreateBuilder(DistributedApplicationOptions)"/>.
/// </summary>
public sealed class DistributedApplicationOptions
{
    private readonly Lazy<Assembly?> _assembly;
    private readonly Lazy<string?> _projectDirectoryLazy;
    private readonly Lazy<string?> _projectNameLazy;
    private readonly Lazy<string?> _dashboardApplicationNameLazy;
    private readonly Lazy<string?> _appHostFilePathLazy;
    private readonly Lazy<string?> _configurationLazy;
    private readonly Lazy<string?> _globalArtifactsPathLazy;
    // This is for testing
    private string? _projectDirectory;
    private bool _projectDirectorySet;
    private string? _projectName;
    private string? _dashboardApplicationName;
    private string? _appHostFilePath;

    /// <summary>
    /// Initializes a new instance of <see cref="DistributedApplicationOptions"/>.
    /// </summary>
    public DistributedApplicationOptions()
    {
        _assembly = new(ResolveAssembly);
        _projectDirectoryLazy = new(ResolveProjectDirectory);
        _projectNameLazy = new(ResolveProjectName);
        _dashboardApplicationNameLazy = new(ResolveDashboardApplicationName);
        _appHostFilePathLazy = new(ResolveAppHostFilePath);
        _configurationLazy = new(ResolveConfiguration);
        _globalArtifactsPathLazy = new(ResolveGlobalArtifactsPath);
    }

    /// <summary>
    /// When containers are used, use this value instead to override the container registry
    /// that is specified.
    /// </summary>
    public string? ContainerRegistryOverride { get; set; }

    /// <summary>
    /// Enables resource logging. Logs will be written to the logger category (ApplicationName.Resources.{resourceName}).
    /// </summary>
    public bool EnableResourceLogging { get; set; }

    /// <summary>
    /// Gets or sets whether resources that support watching are watched by default in run mode.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to watch them by default, <see langword="false"/> to run them unwatched by default, or
    /// <see langword="null"/> to use the built-in default.
    /// </value>
    /// <remarks>
    /// <para>
    /// Watching applies source changes to a resource while it runs. Integrations that support it decide which of their
    /// resources can be watched, and they can let individual resources override this default.
    /// </para>
    /// <para>
    /// The <c>AppHost:Run:DefaultResourceWatchEnabled</c> configuration value, from any configuration source such as
    /// <c>appsettings.json</c>, environment variables, or command-line arguments, takes precedence over this option, and
    /// the tool that launches the AppHost can turn the default off for a single run. The resolved value is available as
    /// <see cref="RunConfiguration.DefaultResourceWatchEnabled"/>.
    /// </para>
    /// <para>
    /// This is an experimental feature and may change in future releases.
    /// </para>
    /// </remarks>
    /// <example>
    /// Turn watching off by default for an AppHost:
    /// <code lang="csharp">
    /// #pragma warning disable ASPIREWATCH001
    ///
    /// var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
    /// {
    ///     Args = args,
    ///     DefaultResourceWatchEnabled = false
    /// });
    ///
    /// #pragma warning restore ASPIREWATCH001
    /// </code>
    /// </example>
    [Experimental("ASPIREWATCH001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public bool? DefaultResourceWatchEnabled { get; set; }

    /// <summary>
    /// The command line arguments.
    /// </summary>
    public string[]? Args { get; set; }

    /// <summary>
    /// The AssemblyName of the AppHost project for loading configuration attributes; if not set defaults to Assembly.GetEntryAssembly().
    /// </summary>
    public string? AssemblyName { get; set; }

    /// <summary>
    /// Determines whether the dashboard is disabled.
    /// </summary>
    public bool DisableDashboard { get; set; }

    internal Assembly? Assembly => _assembly.Value;

    internal string? Configuration => _configurationLazy.Value;

    /// <summary>
    /// Gets the artifacts path that was passed to the AppHost build as a global MSBuild property
    /// (for example, via <c>dotnet build --artifacts-path</c>), if any.
    /// </summary>
    internal string? GlobalArtifactsPath
    {
        get => _globalArtifactsPathSet ? _globalArtifactsPath : _globalArtifactsPathLazy.Value;
        set
        {
            _globalArtifactsPath = value;
            _globalArtifactsPathSet = true;
        }
    }

    private string? _globalArtifactsPath;
    private bool _globalArtifactsPathSet;

    /// <summary>
    /// Indicates that the AppHost is authored in a guest language (TypeScript, Python, etc.). The resolved
    /// <see cref="Assembly"/> is then the prebuilt AppHost server, whose build configuration must not leak
    /// into the resources launched by the user's AppHost.
    /// </summary>
    internal bool IsGuestAppHost { get; init; }

    internal string? ContentRootPath { get; set; }

    internal IEnumerable<KeyValuePair<string, string?>>? DefaultConfiguration { get; set; }

    /// <summary>
    /// The directory containing the AppHost project file. If not set, defaults to the directory resolved from assembly metadata.
    /// </summary>
    public string? ProjectDirectory
    {
        get => _projectDirectorySet ? _projectDirectory : _projectDirectoryLazy.Value;
        set
        {
            _projectDirectory = value;
            _projectDirectorySet = true;
        }
    }

    internal string? ProjectName
    {
        get => _projectName ?? _projectNameLazy.Value;
        set => _projectName = value;
    }

    /// <summary>
    /// The application name to display in the dashboard. For source-file app hosts, this defaults to the AppHost directory name.
    /// For other apps, it falls back to the environment's application name.
    /// </summary>
    public string? DashboardApplicationName
    {
        get => _dashboardApplicationName ?? _dashboardApplicationNameLazy.Value;
        set => _dashboardApplicationName = value;
    }

    /// <summary>
    /// Gets or sets the fully qualified path to the AppHost file (either .csproj, .cs, .ts, or .py file).
    /// For .csproj-based AppHosts, this returns the path to the .csproj file.
    /// For single-file or polyglot AppHosts, this returns the path to the source file.
    /// </summary>
    internal string? AppHostFilePath
    {
        get => _appHostFilePath ?? _appHostFilePathLazy.Value;
        set => _appHostFilePath = value;
    }

    internal bool DashboardEnabled => !DisableDashboard;

    /// <summary>
    /// Allows the use of HTTP urls for for the AppHost resource endpoint.
    /// </summary>
    public bool AllowUnsecuredTransport { get; set; }

    /// <summary>
    /// Whether to attempt to implicitly add trust for developer certificates (currently the ASP.NET development certificate)
    /// by default at runtime. Disabling this option will also disable the automatic use of the developer certificate for server authentication.
    /// </summary>
    public bool? TrustDeveloperCertificate { get; set; }

    /// <summary>
    /// Whether to attempt to implicitly use a developer certificate (currently the ASP.NET Core development certificate) for server authentication for non-ASP.NET resources
    /// by default at runtime.
    /// </summary>
    public bool? DeveloperCertificateDefaultHttpsTerminationEnabled { get; set; }

    private string? ResolveProjectDirectory()
    {
        var assemblyMetadata = Assembly?.GetCustomAttributes<AssemblyMetadataAttribute>();
        return GetMetadataValue(assemblyMetadata, "AppHostProjectPath");
    }

    private string? ResolveProjectName()
    {
        var assemblyMetadata = Assembly?.GetCustomAttributes<AssemblyMetadataAttribute>();
        return GetMetadataValue(assemblyMetadata, "AppHostProjectName");
    }

    private string? ResolveDashboardApplicationName()
    {
        var appHostFilePath = AppHostFilePath;
        if (string.IsNullOrEmpty(appHostFilePath) || string.Equals(Path.GetExtension(appHostFilePath), ".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var projectDirectory = ProjectDirectory;
        if (!string.IsNullOrEmpty(projectDirectory))
        {
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(projectDirectory));
        }

        var appHostDirectory = Path.GetDirectoryName(appHostFilePath);
        return string.IsNullOrEmpty(appHostDirectory)
            ? null
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(appHostDirectory));
    }

    private string? ResolveAppHostFilePath()
    {
        // For single-file app hosts, the EntryPointFilePath AppContext data contains the path to the .cs file
        var entryPointFilePath = AppContext.GetData("EntryPointFilePath") as string;
        if (!string.IsNullOrEmpty(entryPointFilePath))
        {
            return Path.GetFullPath(entryPointFilePath);
        }

        // For .csproj-based app hosts, check assembly metadata for the project path
        var assemblyMetadata = Assembly?.GetCustomAttributes<AssemblyMetadataAttribute>();
        var projectPath = GetMetadataValue(assemblyMetadata, "AppHostProjectPath");

        if (!string.IsNullOrEmpty(projectPath))
        {
            // The metadata may contain either the full path to the .csproj file or just the project directory.
            // If it's a directory, combine with the project name to form the .csproj file path.
            var fullPath = Path.GetFullPath(projectPath);
            if (Directory.Exists(fullPath))
            {
                var name = ProjectName;
                if (!string.IsNullOrEmpty(name))
                {
                    var csprojPath = Path.Combine(fullPath, $"{name}.csproj");
                    if (File.Exists(csprojPath))
                    {
                        return csprojPath;
                    }
                }
                // If we can't resolve the file, fall through to fallback logic below.
            }
            else if (File.Exists(fullPath) && fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return fullPath;
            }
            // If neither, fall through to fallback logic below.
        }

        // Fallback: construct the path from directory and project name
        var projectDirectory = ProjectDirectory;
        var projectName = ProjectName;

        if (!string.IsNullOrEmpty(projectDirectory) && !string.IsNullOrEmpty(projectName))
        {
            var csprojPath = Path.Combine(projectDirectory, $"{projectName}.csproj");
            if (File.Exists(csprojPath))
            {
                return Path.GetFullPath(csprojPath);
            }
        }

        return null;
    }

    private Assembly? ResolveAssembly()
    {
        // Calculate DCP locations from configuration options
        var appHostAssembly = Assembly.GetEntryAssembly();
        if (!string.IsNullOrEmpty(AssemblyName))
        {
            try
            {
                // Find an assembly in the current AppDomain with the given name
                appHostAssembly = Assembly.Load(AssemblyName);
                if (appHostAssembly == null)
                {
                    throw new FileNotFoundException($"No assembly with name '{AssemblyName}' exists in the current AppDomain.");
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load AppHost assembly '{AssemblyName}' specified in {nameof(DistributedApplicationOptions)}.", ex);
            }
        }
        return appHostAssembly;
    }

    private string? ResolveConfiguration()
    {
        if (IsGuestAppHost)
        {
            return null;
        }

        return Assembly?.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
    }

    private string? ResolveGlobalArtifactsPath()
    {
        if (IsGuestAppHost)
        {
            return null;
        }

        var assemblyMetadata = Assembly?.GetCustomAttributes<AssemblyMetadataAttribute>();
        var artifactsPath = GetMetadataValue(assemblyMetadata, "AppHostGlobalArtifactsPath");
        return string.IsNullOrWhiteSpace(artifactsPath) ? null : artifactsPath;
    }

    private static string? GetMetadataValue(IEnumerable<AssemblyMetadataAttribute>? assemblyMetadata, string key)
    {
        return assemblyMetadata?.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))?.Value;
    }
}
