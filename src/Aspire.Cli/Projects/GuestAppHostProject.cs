// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.IO.Hashing;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Certificates;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.DotNet;
using Aspire.Cli.Exceptions;
using Aspire.Cli.Interaction;
using Aspire.Cli.Npm;
using Aspire.Cli.Packaging;
using Aspire.Cli.Processes;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Aspire.Shared.UserSecrets;
using Aspire.TypeSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Semver;
using Spectre.Console;

namespace Aspire.Cli.Projects;

/// <summary>
/// Handler for guest (non-.NET) AppHost projects.
/// Supports any language registered via <see cref="ILanguageDiscovery"/>.
/// </summary>
internal sealed class GuestAppHostProject : IAppHostProject, IGuestAppHostSdkGenerator
{
    private const string DevCertificateCacheDirectoryName = "dev-certs";
    private const string CertificateBundleCacheDirectoryName = "bundles";

    private readonly IInteractionService _interactionService;
    private readonly IAppHostCliBackchannel _backchannel;
    private readonly IAppHostServerProjectFactory _appHostServerProjectFactory;
    private readonly ICertificateService _certificateService;
    private readonly IDotNetCliRunner _runner;
    private readonly IChildProcessFactory _childProcessFactory;
    private readonly IPackagingService _packagingService;
    private readonly IConfiguration _configuration;
    private readonly IFeatures _features;
    private readonly ILanguageDiscovery _languageDiscovery;
    private readonly CliExecutionContext _executionContext;
    private readonly ITemporaryStorage _temporaryStorage;
    private readonly ILogger<GuestAppHostProject> _logger;
    private readonly FileLoggerProvider _fileLoggerProvider;
    private readonly TimeProvider _timeProvider;
    private readonly RunningInstanceManager _runningInstanceManager;
    private readonly ProfilingTelemetry _profilingTelemetry;
    private readonly IProcessTreeGracefulShutdownSignaler _gracefulShutdownSignaler;
    private readonly IGracefulShutdownWindow _shutdownService;
    private readonly IAppHostServerSessionFactory _serverSessionFactory;
    private readonly IEnvironment _environment;
    private readonly AppHostConfigurationProjector _appHostConfigurationProjector;

    // Language is always resolved via constructor
    private readonly LanguageInfo _resolvedLanguage;
    private GuestRuntime? _guestRuntime;

    /// <summary>
    /// Set when the AppHost is Java, so the install path can clear staged dependencies the build tool
    /// will not prune itself. Null for every other language.
    /// </summary>
    private JavaAppHostToolchainResolution? _javaToolchainResolution;

    public GuestAppHostProject(
        LanguageInfo language,
        IInteractionService interactionService,
        IAppHostCliBackchannel backchannel,
        IAppHostServerProjectFactory appHostServerProjectFactory,
        ICertificateService certificateService,
        IDotNetCliRunner runner,
        IChildProcessFactory childProcessFactory,
        IPackagingService packagingService,
        IConfiguration configuration,
        IFeatures features,
        ILanguageDiscovery languageDiscovery,
        CliExecutionContext executionContext,
        IEnvironment environment,
        AppHostConfigurationProjector appHostConfigurationProjector,
        ITemporaryStorage temporaryStorage,
        ILogger<GuestAppHostProject> logger,
        FileLoggerProvider fileLoggerProvider,
        ProfilingTelemetry profilingTelemetry,
        IProcessTreeGracefulShutdownSignaler gracefulShutdownSignaler,
        IGracefulShutdownWindow shutdownService,
        IAppHostServerSessionFactory serverSessionFactory,
        TimeProvider timeProvider)
    {
        _resolvedLanguage = language;
        _interactionService = interactionService;
        _backchannel = backchannel;
        _appHostServerProjectFactory = appHostServerProjectFactory;
        _certificateService = certificateService;
        _runner = runner;
        _childProcessFactory = childProcessFactory;
        _packagingService = packagingService;
        _configuration = configuration;
        _features = features;
        _languageDiscovery = languageDiscovery;
        _executionContext = executionContext;
        _environment = environment;
        _appHostConfigurationProjector = appHostConfigurationProjector;
        _temporaryStorage = temporaryStorage;
        _logger = logger;
        _fileLoggerProvider = fileLoggerProvider;
        _profilingTelemetry = profilingTelemetry;
        _timeProvider = timeProvider;
        _runningInstanceManager = new RunningInstanceManager(_logger, _interactionService, _timeProvider, _profilingTelemetry);
        _gracefulShutdownSignaler = gracefulShutdownSignaler;
        _shutdownService = shutdownService;
        _serverSessionFactory = serverSessionFactory;
    }

    // ═══════════════════════════════════════════════════════════════
    // IDENTITY (Always resolved via constructor)
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public bool IsUnsupported { get; set; }

    /// <inheritdoc />
    public string LanguageId => _resolvedLanguage.LanguageId;

    /// <inheritdoc />
    public string DisplayName => _resolvedLanguage.DisplayName;

    /// <inheritdoc />
    public bool SupportsLaunchProfiles => true;

    private const string LaunchProfileEnvironmentVariableName = "DOTNET_LAUNCH_PROFILE";

    /// <summary>
    /// Gets the effective SDK version from configuration (inherits from parent directories)
    /// or falls back to the default SDK version.
    /// </summary>
    private string GetEffectiveSdkVersion()
    {
        // IConfiguration merges settings from parent directories and global settings.
        // Prefer the new nested sdk:version key and fall back to the legacy sdkVersion key.
        var configuredVersion = _configuration["sdk:version"] ?? _configuration["sdkVersion"];
        if (!string.IsNullOrEmpty(configuredVersion))
        {
            _logger.LogDebug("Using SDK version from configuration: {Version}", configuredVersion);
            return configuredVersion;
        }

        var defaultSdkVersion = _executionContext.IdentitySdkVersion;
        _logger.LogDebug("Using default SDK version: {Version}", defaultSdkVersion);
        return defaultSdkVersion;
    }

    private FileInfo ResolveAppHostFile(DirectoryInfo directory)
    {
        // Restore source aliases use the same file-based workload identity as DCP.
        var appHostPath = FileSystemHelper.FindFirstFile(
            directory.FullName,
            recurseLimit: 0,
            patterns: _resolvedLanguage.DetectionPatterns);
        if (appHostPath is not null)
        {
            return new FileInfo(appHostPath);
        }

        var appHostFileName = _resolvedLanguage.AppHostFileName
            ?? throw new InvalidOperationException($"The {_resolvedLanguage.DisplayName} AppHost file name is not configured.");
        return new FileInfo(Path.Combine(directory.FullName, appHostFileName));
    }

    // ═══════════════════════════════════════════════════════════════
    // DETECTION
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public Task<string[]> GetDetectionPatternsAsync(CancellationToken cancellationToken = default)
    {
        // Return the detection patterns for this specific language
        return Task.FromResult(_resolvedLanguage.DetectionPatterns);
    }

    /// <inheritdoc />
    public bool CanHandle(FileInfo appHostFile)
    {
        // Check if file matches this language's detection patterns
        return _resolvedLanguage.DetectionPatterns.Any(p =>
            appHostFile.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
    }

    // ═══════════════════════════════════════════════════════════════
    // CREATION
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public string? AppHostFileName => _resolvedLanguage.AppHostFileName;

    /// <inheritdoc />
    public bool IsUsingProjectReferences(FileInfo appHostFile)
    {
        // When the CLI is emulating a different build via ASPIRE_CLI_* identity overrides (or the
        // install sidecar), it must behave like the installed CLI it is impersonating — and an
        // installed CLI never resolves Aspire packages through in-repo project references. Without
        // this guard a source (DEBUG) build run from inside the Aspire repo trips
        // AspireRepositoryDetector via its Environment.ProcessPath fallback (it walks up from the
        // CLI binary, not the apphost, and finds the repo's Aspire.slnx), so project-reference mode
        // is reported for an apphost that lives in an arbitrary directory. That short-circuits
        // channel resolution (see IntegrationPackageSearchService.GetConfiguredChannel) and an
        // emulated staging/daily apphost would silently resolve stable nuget.org packages instead of
        // its pinned channel's feed. See docs/specs/cli-identity-sidecar.md.
        if (_executionContext.IdentityOverridden)
        {
            return false;
        }

        return AspireRepositoryDetector.DetectRepositoryRoot(appHostFile.Directory?.FullName) is not null;
    }

    /// <summary>
    /// Gets all integration references including the code generation package for the current language.
    /// </summary>
    private async Task<List<IntegrationReference>> GetIntegrationReferencesAsync(
        AspireConfigFile config,
        DirectoryInfo directory,
        CancellationToken cancellationToken)
    {
        if (KnownFeatures.IsAppHostServerV2Enabled(config) &&
            _resolvedLanguage.LanguageId != "typescript/nodejs")
        {
            throw new NotSupportedException("AppHost Server v2 currently supports TypeScript/Node.js AppHosts only.");
        }

        var defaultSdkVersion = GetEffectiveSdkVersion();
        var integrations = config.GetIntegrationReferences(defaultSdkVersion, GetConfigDirectory(directory).FullName).ToList();
        if (integrations.Any(i => i.Source == IntegrationSource.Npm)
            && !KnownFeatures.IsHostingIntegrationsEnabled(_features, config))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorStrings.HostingIntegrationsFeatureNotEnabled, "aspire config set features.experimentalHostingIntegrations true"));
        }

        var codeGenPackage = await _languageDiscovery.GetPackageForLanguageAsync(_resolvedLanguage.LanguageId, cancellationToken);

        // The config can already declare the code generation integration itself, most often as a
        // project reference in this repo's own playgrounds. Adding the package on top of that puts
        // the same package identity in the closure twice, and when the two resolve to different
        // versions NuGet fails the restore with a package downgrade (NU1605). Package identities are
        // compared case-insensitively because NuGet treats them that way.
        var alreadyDeclared = codeGenPackage is not null
            && integrations.Any(i => string.Equals(i.Name, codeGenPackage, StringComparison.OrdinalIgnoreCase));

        if (codeGenPackage is not null && !alreadyDeclared)
        {
            var codeGenVersion = config.GetEffectiveSdkVersion(defaultSdkVersion);
            integrations.Add(IntegrationReference.FromPackage(codeGenPackage, codeGenVersion));
        }

        return integrations;
    }

    /// <summary>
    /// Resolves the directory containing the nearest aspire.config.json (or legacy settings file)
    /// by searching upward from <paramref name="appHostDirectory"/>.
    /// Falls back to <paramref name="appHostDirectory"/> when no config file is found.
    /// </summary>
    private static DirectoryInfo GetConfigDirectory(DirectoryInfo appHostDirectory)
        => ConfigurationHelper.GetConfigRootDirectory(appHostDirectory);

    private AspireConfigFile LoadConfiguration(DirectoryInfo directory)
    {
        var configDir = GetConfigDirectory(directory);
        try
        {
            var config = AspireConfigFile.LoadOrCreate(configDir.FullName, GetEffectiveSdkVersion());
            _logger.LogInformation("Loaded config from {Directory} (file exists: {Exists})", configDir.FullName, AspireConfigFile.Exists(configDir.FullName));
            return config;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to load configuration from {Directory}", configDir.FullName);
            throw;
        }
    }

    private static void SaveConfiguration(AspireConfigFile config, DirectoryInfo directory)
    {
        var configDir = GetConfigDirectory(directory);
        config.Save(configDir.FullName);
    }

    private string GetPrepareSdkVersion(AspireConfigFile config)
    {
        return config.GetEffectiveSdkVersion(GetEffectiveSdkVersion());
    }

    /// <inheritdoc />
    public Task<string?> GetAspireHostingVersionAsync(FileInfo appHostFile, CancellationToken cancellationToken)
    {
        var defaultSdkVersion = GetEffectiveSdkVersion();

        // Version inspection is read-only. Load an existing config from the same
        // inherited config root used by guest AppHost operations, but do not call
        // LoadOrCreate because merely checking the version must not write config files.
        var config = appHostFile.Directory is { } directory
            ? AspireConfigFile.Load(GetConfigDirectory(directory).FullName)
            : null;

        return Task.FromResult<string?>(config?.GetEffectiveSdkVersion(defaultSdkVersion) ?? defaultSdkVersion);
    }

    /// <summary>
    /// Prepares the AppHost server (creates files and builds for dev mode, restores packages for prebuilt mode).
    /// </summary>
    private static async Task<(bool Success, OutputCollector? Output, string? ChannelName, bool NeedsCodeGen)> PrepareAppHostServerAsync(
        IAppHostServerProject appHostServerProject,
        string sdkVersion,
        List<IntegrationReference> integrations,
        string? requestedChannel,
        string? packageSourceOverride = null,
        string? packageSourceOverridePattern = null,
        CancellationToken cancellationToken = default)
    {
        var result = await appHostServerProject.PrepareAsync(
            sdkVersion,
            integrations,
            requestedChannel,
            packageSourceOverride,
            packageSourceOverridePattern,
            cancellationToken);
        return (result.Success, result.Output, result.ChannelName, result.NeedsCodeGeneration);
    }

    /// <summary>
    /// Builds the AppHost server project and generates SDK code.
    /// </summary>
    /// <returns><see langword="true"/> if the code was generated successfully; otherwise, <see langword="false"/>.</returns>
    internal Task<bool> BuildAndGenerateSdkAsync(DirectoryInfo directory, bool updateDependencies, string? packageSourceOverride = null, CancellationToken cancellationToken = default)
        => BuildAndGenerateSdkAsync(ResolveAppHostFile(directory), updateDependencies, packageSourceOverride, cancellationToken);

    internal Task<bool> BuildAndGenerateSdkAsync(FileInfo appHostFile, bool updateDependencies, string? packageSourceOverride = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appHostFile);

        var directory = appHostFile.Directory!;
        var config = LoadConfiguration(directory);
        return BuildAndGenerateSdkAsync(
            directory,
            appHostFile,
            config,
            config.Channel,
            updateDependencies,
            packageSourceOverride,
            packageSourceOverridePattern: null,
            cancellationToken);
    }

    private async Task<bool> BuildAndGenerateSdkAsync(
        DirectoryInfo directory,
        FileInfo appHostFile,
        AspireConfigFile config,
        string? requestedChannel,
        bool updateDependencies,
        string? packageSourceOverride = null,
        string? packageSourceOverridePattern = null,
        CancellationToken cancellationToken = default)
    {
        // Step 1: Use the supplied config as the source of truth. Update uses an
        // in-memory config here so a failed generation does not leave
        // aspire.config.json pinned to versions the current CLI cannot run.
        var integrations = await GetIntegrationReferencesAsync(config, directory, cancellationToken);
        var sdkVersion = GetPrepareSdkVersion(config);
        var appHostServerProject = await _appHostServerProjectFactory.CreateAsync(directory.FullName, appHostFile, cancellationToken);
        using var serverProjectLifetime = appHostServerProject as IDisposable;

        var (buildSuccess, buildOutput, _, _) = await PrepareAppHostServerAsync(
            appHostServerProject,
            sdkVersion,
            integrations,
            requestedChannel,
            packageSourceOverride,
            packageSourceOverridePattern,
            cancellationToken);
        if (!buildSuccess)
        {
            if (buildOutput is not null)
            {
                _interactionService.DisplayLines(buildOutput.GetLines());
            }
            _interactionService.DisplayError("Failed to prepare AppHost server.");
            return false;
        }

        var hasNpmIntegrationHosts = integrations.Any(integration => integration.Source == IntegrationSource.Npm);

        // Step 2: Generate SDK code via RPC.
        // This must happen before guest AppHost dependency installation because the
        // generated code directory (.aspire/modules) may not exist yet and dependency
        // files reference it.
        var installResult = await GenerateSdkAndInstallDependenciesAsync(
            directory,
            appHostFile,
            appHostServerProject,
            integrations,
            config.SdkVersion,
            serverEnvironmentVariables: null,
            guestEnvironmentVariables: _environment.GetExecutableLookupOverrides(),
            updateDependencies,
            treatMissingJavaScriptToolAsWarning: !hasNpmIntegrationHosts,
            showProgress: false,
            reportEmptyFailureError: true,
            cancellationToken,
            forceCleanInstall: true);

        // npm lifecycle scripts can compile the host's ATS imports. Generate the
        // core SDK and install its transport dependencies before running those scripts.
        if (installResult != 0)
        {
            return false;
        }
        if (!await RestoreIntegrationHostDependenciesAsync(integrations, showProgress: false, cancellationToken))
        {
            _interactionService.DisplayError("Failed to restore one or more integration host packages.");
            return false;
        }

        if (hasNpmIntegrationHosts)
        {
            // npm integration hosts are themselves TypeScript programs that import the
            // generated .aspire/modules SDK in order to call ATS primitives. On a clean restore
            // there is no SDK yet, so the first pass bootstraps the core SDK and installs
            // the AppHost dependencies. The generated transport resolves packages such as
            // vscode-jsonrpc from the AppHost, not the integration host's node_modules.
            // Restart only after those dependencies exist so the hosts can import the
            // transport and contribute their external capabilities.
            _logger.LogDebug("Regenerating SDK after bootstrapping npm integration host dependencies.");
            await using var serverSession = _serverSessionFactory.Create(
                appHostServerProject,
                environmentVariables: appHostServerProject is NativeAppHostServerProject
                    ? new() { [KnownConfigNames.IntegrationHostBootstrap] = "true" }
                    : null,
                debug: false,
                gracefulShutdownSignaler: null,
                shutdownService: null,
                isolateConsole: false,
                ownsProject: false,
                cancellationToken);
            await serverSession.StartAsync();

            var rpcClient = await serverSession.GetRpcClientAsync(cancellationToken);

            await GenerateCodeViaRpcAsync(
                directory.FullName,
                appHostFile,
                rpcClient,
                integrations,
                targetSdkVersion: config.SdkVersion,
                cancellationToken);
        }

        return true;
    }

    private async Task<int> GenerateSdkAndInstallDependenciesAsync(
        DirectoryInfo directory,
        FileInfo? appHostFile,
        IAppHostServerProject appHostServerProject,
        List<IntegrationReference> integrations,
        string? targetSdkVersion,
        Dictionary<string, string>? serverEnvironmentVariables,
        IDictionary<string, string> guestEnvironmentVariables,
        bool updateDependencies,
        bool treatMissingJavaScriptToolAsWarning,
        bool showProgress,
        bool reportEmptyFailureError,
        CancellationToken cancellationToken,
        bool skipDependencyRestore = false,
        bool forceCleanInstall = false)
    {
        // Integration hosts import the SDK being generated here. Skip them explicitly in this
        // core-only pass instead of treating failed host startup as successful discovery.
        // Keep the caller's environment unchanged for the final server.
        var bootstrapEnvironment = serverEnvironmentVariables;
        if (appHostServerProject is NativeAppHostServerProject ||
            integrations.Any(integration => integration.Source == IntegrationSource.Npm))
        {
            bootstrapEnvironment = serverEnvironmentVariables is null ? [] : new(serverEnvironmentVariables);
            bootstrapEnvironment[KnownConfigNames.IntegrationHostBootstrap] = "true";
        }
        await using var serverSession = _serverSessionFactory.Create(
            appHostServerProject,
            bootstrapEnvironment,
            debug: false,
            gracefulShutdownSignaler: null,
            shutdownService: null,
            isolateConsole: false,
            ownsProject: false,
            cancellationToken);

        async Task<IAppHostRpcClient> StartServerAndGenerateCodeAsync()
        {
            await serverSession.StartAsync();

            var rpcClient = await serverSession.GetRpcClientAsync(cancellationToken);
            await GenerateCodeViaRpcAsync(
                directory.FullName,
                appHostFile,
                rpcClient,
                integrations,
                targetSdkVersion,
                cancellationToken);
            return rpcClient;
        }

        // Only code generation is inside the status. Dependency installation shows a status per
        // command, and a nested status would be printed as an extra line instead of a spinner.
        var rpcClient = showProgress
            ? await _interactionService.ShowStatusAsync(InteractionServiceStrings.GeneratingAppHostSdk, StartServerAndGenerateCodeAsync, showElapsedTime: true)
            : await StartServerAndGenerateCodeAsync();

        // SDK generation above is still required to run an already-installed guest, but NoRestore
        // must leave its dependency trees untouched.
        if (skipDependencyRestore)
        {
            return 0;
        }

        return await InstallDependenciesAsync(
            directory,
            rpcClient,
            guestEnvironmentVariables,
            updateDependencies,
            treatMissingJavaScriptToolAsWarning,
            showProgress,
            reportEmptyFailureError,
            cancellationToken,
            forceCleanInstall);
    }

    Task<bool> IGuestAppHostSdkGenerator.BuildAndGenerateSdkAsync(DirectoryInfo directory, string? packageSourceOverride, CancellationToken cancellationToken)
    {
        // Starter templates have just scaffolded their dependency manifests.
        return BuildAndGenerateSdkAsync(directory, updateDependencies: true, packageSourceOverride, cancellationToken);
    }

    // ═══════════════════════════════════════════════════════════════
    // EXECUTION
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public Task<AppHostValidationResult> ValidateAppHostAsync(FileInfo appHostFile, CancellationToken cancellationToken)
    {
        if (IsUnsupported)
        {
            return Task.FromResult(new AppHostValidationResult(IsValid: false, IsUnsupported: true));
        }

        // Check if the file exists
        if (!appHostFile.Exists)
        {
            _logger.LogDebug("AppHost file {File} does not exist", appHostFile.FullName);
            return Task.FromResult(new AppHostValidationResult(IsValid: false));
        }

        // Use the resolved language's detection patterns (set in constructor)
        var patterns = _resolvedLanguage.DetectionPatterns;
        if (!patterns.Any(p => appHostFile.Name.Equals(p, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogDebug("AppHost file {File} does not match {Language} detection patterns: {Patterns}",
                appHostFile.Name, _resolvedLanguage.DisplayName, string.Join(", ", patterns));
            return Task.FromResult(new AppHostValidationResult(IsValid: false));
        }

        // Guest languages don't have the "possibly unbuildable" concept
        // Detailed validation is delegated to the server-side language support
        _logger.LogDebug("Validated {Language} AppHost: {File}", _resolvedLanguage.DisplayName, appHostFile.FullName);
        return Task.FromResult(new AppHostValidationResult(IsValid: true));
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(AppHostProjectContext context, CancellationToken cancellationToken)
    {
        var appHostFile = context.AppHostFile;
        var directory = appHostFile.Directory!;

        _logger.LogDebug("Running {Language} AppHost: {AppHostFile}", DisplayName, appHostFile.FullName);
        var startProjectContext = Activity.Current?.Context ?? default;

        // Captures an exit code surfaced by an internal teardown trigger (currently only the
        // backchannel-fault continuation). Read by the outer OCE catch when the in-flight await
        // throws OCE because we cancelled appHostSystemCts ourselves. -1 = "no internal failure
        // recorded; fall back to Cancelled (130)". Declared at method scope so the catch can read
        // it. Written at most once by the single backchannel continuation, so a plain assignment
        // is sufficient; appHostSystemCts.Cancel() below provides the barrier for the catch's read.
        var internalFaultCode = -1;

        // As for a C# AppHost, a profile selected by an inherited DOTNET_LAUNCH_PROFILE (the SDK's
        // run hook passes its selection that way) applies unless --launch-profile names another.
        var launchProfile = context.LaunchProfile ?? GetInheritedLaunchProfile(context.EnvironmentVariables);

        // A named launch profile must exist and be able to run the AppHost. This is deliberately stricter
        // than `dotnet run` for a C# AppHost, which reports that the profile could not be applied and
        // runs without one.
        if (GetLaunchProfileError(directory, launchProfile) is { } launchProfileError)
        {
            _interactionService.DisplayError(launchProfileError);
            context.BuildCompletionSource?.TrySetResult(false);
            return CliExitCodes.InvalidCommand;
        }

        try
        {
            var config = LoadConfiguration(directory);
            if (KnownFeatures.IsAppHostServerV2Enabled(config) && context.Debug)
            {
                throw new NotSupportedException("AppHost Server v2 does not support server debugging.");
            }
            var integrations = await GetIntegrationReferencesAsync(config, directory, cancellationToken);

            // Step 1: Ensure certificates are trusted
            Dictionary<string, string> certEnvVars;
            try
            {
                var certResult = await _certificateService.EnsureCertificatesTrustedAsync(cancellationToken);
                certEnvVars = new Dictionary<string, string>(certResult.EnvironmentVariables);
            }
            catch
            {
                context.BuildCompletionSource?.TrySetResult(false);
                throw;
            }

            // Step 2: Build/prepare the AppHost server (dependency install happens after server starts)
            // Load config - source of truth for SDK version and packages
            var sdkVersion = GetPrepareSdkVersion(config);
            var appHostServerProject = await _appHostServerProjectFactory.CreateAsync(directory.FullName, appHostFile, cancellationToken);
            using var serverProjectLifetime = appHostServerProject as IDisposable;

            var buildResult = await _interactionService.ShowStatusAsync(
                "Preparing Aspire server...",
                async () =>
                {
                    // Prepare the AppHost server (build for dev mode, restore for prebuilt)
                    var (prepareSuccess, prepareOutput, channelName, needsCodeGen) = await PrepareAppHostServerAsync(appHostServerProject, sdkVersion, integrations, config.Channel, cancellationToken: cancellationToken);
                    if (!prepareSuccess)
                    {
                        return (Success: false, Output: prepareOutput, Error: "Failed to prepare app host.", ChannelName: (string?)null, NeedsCodeGen: false);
                    }

                    return (Success: true, Output: prepareOutput, Error: (string?)null, ChannelName: channelName, NeedsCodeGen: needsCodeGen);
                }, emoji: KnownEmojis.Gear, showElapsedTime: true);

            if (!buildResult.Success)
            {
                // Set OutputCollector so RunCommand can display errors
                context.OutputCollector = buildResult.Output;
                context.BuildCompletionSource?.TrySetResult(false);
                return CliExitCodes.FailedToBuildArtifacts;
            }

            // Store output collector in context for exception handling by RunCommand.
            // This must be set before the guest launch callback signals build completion.
            context.OutputCollector = buildResult.Output;

            // Step 3: Configure launch environment for the AppHost server
            // Read launch settings once and reuse them for both the temporary server and guest AppHost.
            var launchProfileEnvironmentVariables = ReadLaunchSettingsEnvironmentVariables(directory, launchProfile);
            var appHostArguments = GetAppHostArguments(directory, launchProfile, context.UnmatchedTokens);
            var launchSettingsEnvVars = GetServerEnvironmentVariables(
                launchProfileEnvironmentVariables,
                defaultEnvironment: AppHostEnvironmentDefaults.DevelopmentEnvironmentName,
                args: appHostArguments);
            if (context.Isolated)
            {
                launchSettingsEnvVars["DcpPublisher__RandomizePorts"] = "true";
            }
            await _appHostConfigurationProjector.ApplyEnvironmentVariablesAsync(launchSettingsEnvVars, directory, cancellationToken);
            launchSettingsEnvVars[KnownConfigNames.DcpWorkloadId] = AppHostWorkloadId.Create(appHostFile);
            if (appHostServerProject is NativeAppHostServerProject)
            {
                // Auxiliary discovery identifies the guest file, not the native
                // server executable or its working directory.
                launchSettingsEnvVars["AppHost__FilePath"] = appHostFile.FullName;
            }

            // Apply certificate environment variables (e.g., SSL_CERT_DIR on Linux)
            foreach (var kvp in certEnvVars)
            {
                launchSettingsEnvVars[kvp.Key] = kvp.Value;
            }

            // Generate a backchannel socket path for CLI to connect to AppHost server
            var backchannelSocketPath = GetBackchannelSocketPath();

            // Pass the backchannel socket path to AppHost server so it opens a server for CLI communication
            launchSettingsEnvVars[KnownConfigNames.UnixSocketPath] = backchannelSocketPath;

            // Pass synthetic UserSecretsId so AppHost Server can read secrets set via 'aspire secret'
            launchSettingsEnvVars[KnownConfigNames.AspireUserSecretsId] = UserSecretsPathHelper.ComputeSyntheticUserSecretsId(appHostFile.FullName);
            if (context.EnvironmentVariables.TryGetValue(KnownConfigNames.AspireSecretsFile, out var aspireSecretsFile))
            {
                launchSettingsEnvVars[KnownConfigNames.AspireSecretsFile] = aspireSecretsFile;
            }
            if (context.EnvironmentVariables.TryGetValue(KnownConfigNames.InteractivityEnabled, out var interactivityEnabled))
            {
                launchSettingsEnvVars[KnownConfigNames.InteractivityEnabled] = interactivityEnabled;
            }
            if (context.IsTestRun && context.EnvironmentVariables.TryGetValue(KnownConfigNames.TestOutputPath, out var testOutputPath))
            {
                // Hosting executes test setup in the server, not in the guest AppHost client.
                // Apply this after launch-profile/configuration projection so the current run wins.
                launchSettingsEnvVars[KnownConfigNames.TestOutputPath] = testOutputPath;
            }

            var enableHotReload = !context.NoBuild && !context.IsTestRun && _features.IsFeatureEnabled(KnownFeatures.DefaultWatchEnabled, defaultValue: false);

            var environmentVariables = CreateGuestEnvironmentVariables(
                context.EnvironmentVariables,
                launchProfileEnvironmentVariables,
                certEnvVars,
                defaultEnvironment: AppHostEnvironmentDefaults.DevelopmentEnvironmentName,
                args: appHostArguments);
            var hasNpmIntegrationHosts = integrations.Any(integration => integration.Source == IntegrationSource.Npm);
            if (hasNpmIntegrationHosts)
            {
                var bootstrapResult = await GenerateSdkAndInstallDependenciesAsync(
                    directory,
                    appHostFile,
                    appHostServerProject,
                    integrations,
                    config.SdkVersion,
                    launchSettingsEnvVars,
                    environmentVariables,
                    updateDependencies: false,
                    treatMissingJavaScriptToolAsWarning: false,
                    showProgress: true,
                    reportEmptyFailureError: true,
                    cancellationToken,
                    skipDependencyRestore: context.NoRestore);
                if (bootstrapResult != 0)
                {
                    context.BuildCompletionSource?.TrySetResult(false);
                    return bootstrapResult;
                }
            }

            // Host lifecycle scripts need the bootstrap SDK, but the final server
            // must not start until all integration dependencies are installed.
            if (!context.NoRestore && !await RestoreIntegrationHostDependenciesAsync(integrations, showProgress: true, cancellationToken))
            {
                _interactionService.DisplayError("Failed to restore one or more integration host packages.");
                context.BuildCompletionSource?.TrySetResult(false);
                return CliExitCodes.FailedToBuildArtifacts;
            }

            // Step 4: Start the AppHost server process. The linked stop CTS is the only termination
            // trigger we hand to the session; cancelling it (here or via the outer cancellationToken)
            // is how we ask the session to kill its child process. The outer cancellationToken IS
            // CCM.Token (see Program.Main), so a user Ctrl+C lands here automatically.
            using var serverStopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var serverSession = _serverSessionFactory.Create(
                appHostServerProject,
                launchSettingsEnvVars,
                context.Debug,
                _gracefulShutdownSignaler,
                _shutdownService,
                // Isolate the child console so a user Ctrl+C reaches the CLI (and drives the shared
                // shutdown ladder) rather than terminating the server child directly.
                isolateConsole: true,
                ownsProject: false,
                serverStopCts.Token);
            Task<int> serverCompletion;
            IAppHostRpcClient rpcClient;
            using (_profilingTelemetry.StartRunAppHostStartAppHostServer())
            {
                await serverSession.StartAsync();
                serverCompletion = serverSession.WaitForExitAsync();

                try
                {
                    // Step 5: Connect to server for RPC calls. The connection helper retries until
                    // the RPC socket is available and fails early if the server process exits — it
                    // races the connect against the server-exit signal, so a server that crashes on
                    // startup surfaces immediately (no fixed start-up delay to wait through).
                    var needsCodeGen = buildResult.NeedsCodeGen || hasNpmIntegrationHosts;
                    rpcClient = await _interactionService.ShowStatusAsync(
                        needsCodeGen ? InteractionServiceStrings.GeneratingAppHostSdk : InteractionServiceStrings.StartingAspireServer,
                        async () =>
                        {
                            var client = await serverSession.GetRpcClientAsync(cancellationToken);

                            // Step 6: Generate SDK code via RPC if needed
                            // This must happen before dependency installation because the generated
                            // code directory (.aspire/modules) may not exist yet (e.g., freshly cloned project)
                            // and dependency files (pylock.toml, requirements.txt) reference it.
                            if (needsCodeGen)
                            {
                                await GenerateCodeViaRpcAsync(
                                    directory.FullName,
                                    appHostFile,
                                    client,
                                    integrations,
                                    cancellationToken: cancellationToken);
                            }

                            await EnsureRuntimeCreatedAsync(directory, client, cancellationToken);
                            return client;
                        },
                        showElapsedTime: true);
                }
                catch (Exception) when (serverSession.HasServerExited == true && !cancellationToken.IsCancellationRequested)
                {
                    // If the helper server exits while we are connecting or making setup RPC calls,
                    // its captured output is the only place the real startup failure may be recorded.
                    // serverSession is in an `await using` scope, so returning here disposes it.
                    context.BuildCompletionSource?.TrySetResult(false);
                    _interactionService.DisplayLines(serverSession.Output!.GetLines());
                    _interactionService.DisplayError("App host exited unexpectedly.");
                    return CliExitCodes.FailedToDotnetRunAppHost;
                }
            }
            var socketPath = serverSession.SocketPath!;
            var appHostServerOutputCollector = serverSession.Output!;
            var authenticationToken = serverSession.AuthenticationToken;

            // The backchannel completion source is the contract with RunCommand
            // We signal this when the backchannel is ready, RunCommand uses it for UX
            var backchannelCompletionSource = context.BackchannelCompletionSource ?? new TaskCompletionSource<IAppHostCliBackchannel>();

            // Internal escalation CTS for the AppHost system. We cancel this when something fatal
            // happens to either the server or the guest (e.g. backchannel polling fails after the
            // configured timeout, the server exits unexpectedly) so the remaining process gets torn down
            // promptly. Without this, a hung guest can keep pendingRun alive forever after the CLI
            // has already given up on the backchannel, causing aspire run/start to hang instead of
            // surfacing the failure. Linked to the outer cancellationToken (which IS CCM.Token in
            // production wiring), so user Ctrl+C propagates here automatically.
            using var appHostSystemCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var appHostSystemToken = appHostSystemCts.Token;

            // Guard the backchannel continuation from touching the disposed appHostSystemCts after
            // RunAsync has already returned. The continuation can fault late, so the Cancel() call
            // is wrapped in a try/catch (ObjectDisposedException) — that catch is the authoritative
            // protection against the disposal race.

            // When the backchannel polling task gives up (timeout, server process exit, or other
            // fatal connection error), escalate to tearing down the whole AppHost system by
            // cancelling the local CTS. The disposable cleanup ladder (`await using serverSession`
            // / launcher) runs as the in-flight await unwinds, force-killing children if needed.
            // The BackchannelCompletionSource only signals readiness/connectivity — it never
            // causes the server or guest to be killed on its own, so we wire that here.
            _ = backchannelCompletionSource.Task.ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        // The outer OCE catch reads this when the in-flight await throws because we
                        // cancelled below.
                        internalFaultCode = CliExitCodes.FailedToDotnetRunAppHost;
                        try
                        {
                            appHostSystemCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Continuation lost the race against `using var appHostSystemCts`
                            // disposal in the enclosing scope. The run already exited via another
                            // path, so nothing more to do here.
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            int guestExitCode;
            OutputCollector? guestOutput;
            IGuestProcessLauncher? launcher = null;
            var guestAppHostLaunched = false;
            using (var guestStartupActivity = _profilingTelemetry.StartRunAppHostStartGuestAppHost(_resolvedLanguage.LanguageId))
            {
                // Step 7: Install dependencies (using GuestRuntime)
                // npm integration hosts already required installation during SDK bootstrapping.
                var installResult = hasNpmIntegrationHosts || context.NoRestore ? 0 : await InstallDependenciesAsync(
                        directory,
                        rpcClient,
                        environmentVariables,
                        updateDependencies: false,
                        treatMissingJavaScriptToolAsWarning: false,
                        showProgress: true,
                        reportEmptyFailureError: true,
                        cancellationToken);
                if (installResult != 0)
                {
                    context.BuildCompletionSource?.TrySetResult(false);
                    // `await using serverSession` runs the per-process shutdown ladder as we unwind.
                    return installResult;
                }

                // Step 8: Execute the guest apphost

                environmentVariables["REMOTE_APP_HOST_SOCKET_PATH"] = socketPath;
                environmentVariables["ASPIRE_PROJECT_DIRECTORY"] = directory.FullName;
                environmentVariables["ASPIRE_APPHOST_FILEPATH"] = appHostFile.FullName;
                environmentVariables[KnownConfigNames.RemoteAppHostToken] = authenticationToken;

                if (_guestRuntime is null)
                {
                    context.BuildCompletionSource?.TrySetResult(false);
                    _interactionService.DisplayError("GuestRuntime not initialized.");
                    return CliExitCodes.FailedToDotnetRunAppHost;
                }

                if (_guestRuntime.CertificateBundleEnvironmentVariable is { } certificateBundleEnvironmentVariable)
                {
                    var devCertPemPath = _certificateService.ExportDevCertificatePem(cancellationToken);
                    await ConfigureCertificateBundleEnvironmentAsync(
                        environmentVariables,
                        directory,
                        devCertPemPath,
                        certificateBundleEnvironmentVariable,
                        _guestRuntime.Language.Replace('/', '-'),
                        cancellationToken);
                }

                // Pass debug flag to the guest process
                if (context.Debug)
                {
                    environmentVariables["ASPIRE_DEBUG"] = "true";
                }

                // Check if the extension should launch the guest app host (for VS Code debugging).
                // This mirrors the pattern in DotNetCliRunner.ExecuteAsync for .NET app hosts.
                // The RuntimeSpec declares the required extension capability (e.g., "node" for TypeScript);
                // only use the extension launcher when the runtime requests it and the extension supports it.
                if (!context.IsTestRun && _guestRuntime.ExtensionLaunchCapability is { } requiredCapability
                    && ExtensionHelper.IsExtensionHost(_interactionService, out var extensionInteractionService, out var extensionBackchannel)
                    && await extensionBackchannel.HasCapabilityAsync(requiredCapability, cancellationToken))
                {
                    launcher = new ExtensionGuestLauncher(extensionInteractionService, appHostFile, context.StartDebugSession);
                }
                else
                {
                    launcher = _guestRuntime.CreateDefaultLauncher();
                }

                // Start guest apphost - it will connect to AppHost server, define resources.
                // If launcher is an ExtensionGuestLauncher, it delegates to the VS Code extension.
                Task StartBackchannelConnectionAfterGuestAppHostLaunchesAsync()
                {
                    // Guest runtimes can fail during dependency installation or pre-execute checks before
                    // the AppHost is invoked. Signal build completion only after that preparation and the
                    // launch itself succeed, then begin polling the server backchannel. This keeps all
                    // pre-launch work outside ASPIRE_CLI_START_TIMEOUT.
                    //
                    // Use the AppHost system token so that a guest-side failure (which faults the
                    // backchannel completion source and cancels appHostSystemCts) stops the polling loop
                    // promptly.
                    guestAppHostLaunched = true;
                    context.BuildCompletionSource?.TrySetResult(true);
                    _ = StartBackchannelConnectionAsync(
                        serverSession,
                        backchannelSocketPath,
                        backchannelCompletionSource,
                        enableHotReload,
                        startProjectContext,
                        appHostSystemToken,
                        onServerFailure: null);
                    return Task.CompletedTask;
                }

                // Pass appHostSystemToken so a fatal backchannel failure (or user cancellation, since
                // appHostSystemCts is linked to cancellationToken AND CCM.Token) tears down the guest
                // process. The launcher will kill the guest's process tree when this token cancels.
                // Pass GuestLaunchOptions so the launcher uses an isolated console + graceful
                // shutdown on Windows, matching what the AppHost server already does.
                var guestLaunchOptions = new GuestLaunchOptions(
                    IsolateConsoleForGracefulShutdown: true,
                    GracefulShutdownSignaler: _gracefulShutdownSignaler,
                    ShutdownService: _shutdownService);
                (guestExitCode, guestOutput) = await ExecuteGuestAppHostAsync(
                    appHostFile, directory, environmentVariables, enableHotReload, context.NoBuild, rpcClient, launcher, StartBackchannelConnectionAfterGuestAppHostLaunchesAsync, guestLaunchOptions, appHostSystemToken);
            }

            // If the user cancelled (Ctrl+C), surface that as cancellation instead of a "guest failed"
            // run. ProcessGuestLauncher swallows the OperationCanceledException internally so the
            // process exit code can flow back, so we re-derive cancellation from the outer token here.
            if (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            // A non-zero exit code at this point means either:
            //  - The in-CLI portion of the guest run (e.g. a TypeScript PreExecute `tsc --noEmit` step)
            //    failed before the actual AppHost was launched.
            //  - The guest AppHost itself failed (syntax error, unhandled exception, etc).
            //  - The AppHost system escalation killed the guest because the server backchannel never
            //    came up (appHostSystemCts was cancelled by a backchannel failure). In this case the
            //    guest's own output may be empty - the relevant diagnostics are in the server output
            //    (e.g. DCP model validation errors).
            // Surface the failure regardless of launcher type, otherwise the extension flow would
            // silently hang awaiting serverCompletion for an apphost that was never started.
            if (guestExitCode != 0)
            {
                if (guestAppHostLaunched)
                {
                    _logger.LogError("{Language} apphost exited with code {ExitCode}", DisplayName, guestExitCode);
                }
                else
                {
                    _logger.LogError("{Language} AppHost build failed with code {ExitCode}", DisplayName, guestExitCode);
                }

                // Merge any captured AppHost server output into context.OutputCollector so RunCommand's
                // post-failure UX (DisplayRecentAppHostStartupOutput) surfaces it. This is especially
                // important when the run failed because of a server-side issue like a DCP model
                // validation error that the user would otherwise never see - the guest is just hung
                // waiting on the RPC at that point and produces no output of its own.
                MergeServerOutputIntoContextCollector(context, appHostServerOutputCollector);

                // Surface the captured output (e.g. tsc errors from a TypeScript PreExecute step)
                // so the user can see why the apphost failed. In the extension flow,
                // ExtensionInteractionService.DisplayLines routes these lines through the
                // backchannel without also writing them to the CLI's captured stdout/stderr.
                if (guestOutput is not null)
                {
                    _interactionService.DisplayLines(guestOutput.GetLines());
                }

                if (guestAppHostLaunched)
                {
                    // Once launch succeeds, fail the backchannel wait so RunCommand surfaces the
                    // AppHost failure instead of waiting for startup to complete.
                    var error = new InvalidOperationException($"The {DisplayName} apphost failed.");
                    context.BackchannelCompletionSource?.TrySetException(error);
                }
                else
                {
                    // Dependency installation and pre-execute checks are preparation work. Their
                    // detailed output was displayed above; complete the build signal so RunCommand
                    // reports the standard project build failure without starting the startup budget.
                    context.BuildCompletionSource?.TrySetResult(false);
                }

                // A pre-launch failure completes the build signal with false. Once launch has
                // succeeded, the backchannel exception instead ends RunCommand's startup wait.
                return guestExitCode;
            }

            if (context.IsTestRun)
            {
                // A clean guest exit does not prove that the server shut down successfully.
                // Drive its existing shutdown ladder, then retain failure/forced-kill exit codes
                // instead of discarding them in the best-effort session disposal path.
                await serverStopCts.CancelAsync();
                var serverExitCode = await serverCompletion.WaitAsync(cancellationToken);
                if (serverExitCode != 0)
                {
                    MergeServerOutputIntoContextCollector(context, appHostServerOutputCollector);
                    _logger.LogError("AppHost server exited with code {ExitCode} after test execution.", serverExitCode);
                }

                return serverExitCode;
            }

            // Extension-managed and watch runs wait for the server to exit. In other runs the
            // guest already finished cleanly, so let disposal tear down the server.
            if (launcher is not ExtensionGuestLauncher && !enableHotReload)
            {
                return 0;
            }

            var exitCode = await serverCompletion.WaitAsync(cancellationToken);
            // Graceful shutdown can complete the server task before WaitAsync observes cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            // Signal that build/preparation failed so RunCommand doesn't hang waiting
            context.BuildCompletionSource?.TrySetResult(false);
            // If an internal teardown trigger captured an exit code (currently only the
            // backchannel-fault continuation), surface it rather than the generic Cancelled.
            // Falls back to Cancelled (130) for ambient cancellation paths.
            return internalFaultCode != -1 ? internalFaultCode : CliExitCodes.Cancelled;
        }
        catch (AppHostCodeGenerationException ex)
        {
            // We already rendered an actionable, tiered diagnostic in GenerateCodeViaRpcAsync.
            // Avoid double-printing here — just log and return the standard failure exit code.
            context.BuildCompletionSource?.TrySetResult(false);
            _logger.LogError(ex, "Code generation failed for {Language} AppHost", DisplayName);
            return CliExitCodes.FailedToDotnetRunAppHost;
        }
        catch (BundleExtractionException)
        {
            context.BuildCompletionSource?.TrySetResult(false);
            // Let RunCommand show the recovery advice and record telemetry before returning the exit code.
            throw;
        }
        catch (Exception ex)
        {
            // Signal that build/preparation failed so RunCommand doesn't hang waiting
            context.BuildCompletionSource?.TrySetResult(false);
            _logger.LogError(ex, "Failed to run {Language} AppHost", DisplayName);
            _interactionService.DisplayError($"Failed to run {DisplayName} AppHost: {ex.Message}");

            return CliExitCodes.FailedToDotnetRunAppHost;
        }
    }

    internal Dictionary<string, string> GetServerEnvironmentVariables(
        DirectoryInfo directory,
        string? defaultEnvironment = AppHostEnvironmentDefaults.DevelopmentEnvironmentName,
        bool includeLaunchProfileEnvironmentVariables = true,
        string[]? args = null)
    {
        return GetServerEnvironmentVariables(
            ReadLaunchSettingsEnvironmentVariables(directory),
            defaultEnvironment,
            includeLaunchProfileEnvironmentVariables,
            args: args);
    }

    internal static Dictionary<string, string> GetServerEnvironmentVariables(
        IDictionary<string, string>? launchProfileEnvironmentVariables,
        string? defaultEnvironment = AppHostEnvironmentDefaults.DevelopmentEnvironmentName,
        bool includeLaunchProfileEnvironmentVariables = true,
        IReadOnlyDictionary<string, string?>? inheritedEnvironmentVariables = null,
        string[]? args = null)
    {
        var envVars = new Dictionary<string, string>();
        MergeLaunchProfileEnvironmentVariables(launchProfileEnvironmentVariables, envVars, includeLaunchProfileEnvironmentVariables);
        AppHostEnvironmentDefaults.ApplyEffectiveEnvironment(envVars, defaultEnvironment, inheritedEnvironmentVariables, args);
        return envVars;
    }

    /// <summary>
    /// Restores per-language dependencies for every npm-style integration host the user
    /// declared in <c>aspire.config.json</c>. Runs once during the CLI restore phase, before
    /// the AppHost server is launched. Symmetric with how <c>dotnet build</c> on the AppHost
    /// server csproj triggers .NET (NuGet) restore — this fills the same role for non-.NET
    /// integration hosts.
    ///
    /// The install command itself is hard-coded to <c>npm install</c> for now, since
    /// <c>typescript/nodejs</c> is the only language wired up. When more languages land, this
    /// fans out into a per-language registry (probably mirrored from the server-side
    /// <c>ILanguageSupport.GetIntegrationHostSpec().InstallDependencies</c>).
    ///
    /// Returns <c>true</c> if every install succeeded (or there were no integration hosts);
    /// <c>false</c> if any install failed. Failures are logged with full context so the user
    /// can debug without inspecting hidden state.
    /// </summary>
    private async Task<bool> RestoreIntegrationHostDependenciesAsync(
        IEnumerable<IntegrationReference> integrations,
        bool showProgress,
        CancellationToken cancellationToken)
    {
        var npmIntegrations = integrations.Where(i => i.Source == IntegrationSource.Npm).ToList();
        if (npmIntegrations.Count == 0)
        {
            return true;
        }

        _logger.LogInformation(
            "Restoring dependencies for {Count} integration host(s)...",
            npmIntegrations.Count);

        if (!CommandPathResolver.TryResolveCommand("npm", out var npmPath, out var npmError))
        {
            _logger.LogError(
                "Cannot restore integration host dependencies: {Error}. " +
                "Install Node.js (https://nodejs.org) and ensure `npm` is on PATH.",
                npmError);
            return false;
        }

        foreach (var integration in npmIntegrations)
        {
            var hostDir = Path.GetDirectoryName(integration.Path!)!;

            if (!Directory.Exists(hostDir))
            {
                _logger.LogError(
                    "Integration host '{Name}' references entry point '{HostEntryPoint}', " +
                    "but the directory '{HostDir}' does not exist. " +
                    "Check the npm source path in aspire.config.json.",
                    integration.Name, integration.Path, hostDir);
                return false;
            }

            _logger.LogInformation(
                "Restoring '{Name}': running `npm install` in {HostDir}",
                integration.Name, hostDir);

            var installTask = () => InstallIntegrationHostPackageAsync(integration.Name, npmPath!, hostDir, cancellationToken);
            var installed = showProgress
                ? await _interactionService.ShowStatusAsync(
                    string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.InstallingIntegrationHostPackagesFormat, integration.Name),
                    installTask,
                    showElapsedTime: true)
                : await installTask();
            if (!installed)
            {
                return false;
            }

            _logger.LogInformation(
                "Restored integration host '{Name}'.",
                integration.Name);
        }

        return true;
    }

    internal async Task<bool> InstallIntegrationHostPackageAsync(string name, string npmPath, string hostDir, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resultDirectory = _temporaryStorage.CreateTempSubdirectory("int-");
        try
        {
            var exitCodePath = Path.Combine(resultDirectory.FullName, "exit-code");
            var startInfo = NpmRunner.CreateNpmProcessStartInfo(npmPath, ["install"], hostDir, _environment, null);
            await using var execution = _childProcessFactory.Create(
                startInfo,
                new ChildProcessOptions
                {
                    Lifetime = ChildProcessLifetime.OwnedTree,
                    CompletionPath = exitCodePath,
                    StandardOutputCallback = line => _logger.LogInformation("[npm install: {Name}] {Line}", name, line),
                    StandardErrorCallback = line => _logger.LogWarning("[npm install: {Name}] {Line}", name, line)
                });
            _logger.LogInformation("Installing dependencies for integration host '{Name}': {Command} install (cwd: {Directory}).", name, npmPath, hostDir);
            if (!await execution.StartAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Could not start dependency installation for integration host '{name}' (cwd: {hostDir}).");
            }
            var scope = new ProcessScope(execution, _logger, $"npm install: {name}");
            Exception? failure = null;
            int supervisorExitCode;
            try
            {
                supervisorExitCode = await scope.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                await scope.DisposeAsync(failure).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(exitCodePath))
            {
                _logger.LogError(
                    "`npm install` for integration host '{Name}' did not report completion (supervisor exit code {ExitCode}, cwd: {Directory}). Check its startup diagnostics.",
                    name, supervisorExitCode, hostDir);
                return false;
            }
            // The private completion file contains one invariant decimal exit code, e.g. "0" or
            // "23". It is authoritative only after the guardian and its process scope are reaped.
            var exitCode = int.Parse(await File.ReadAllTextAsync(exitCodePath, cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (exitCode != 0)
            {
                _logger.LogError("`npm install` for integration host '{Name}' failed with exit code {ExitCode} (cwd: {Directory}).", name, exitCode, hostDir);
                return false;
            }
            _logger.LogInformation("Installed dependencies for integration host '{Name}'; process scope cleanup completed.", name);

            return true;
        }
        finally
        {
            resultDirectory.Delete(recursive: true);
        }
    }

    internal Dictionary<string, string> CreateGuestEnvironmentVariables(
        DirectoryInfo directory,
        IDictionary<string, string> contextEnvironmentVariables,
        IDictionary<string, string>? additionalEnvironmentVariables = null,
        string? defaultEnvironment = null,
        bool includeLaunchProfileEnvironmentVariables = true,
        string[]? args = null)
    {
        return CreateGuestEnvironmentVariables(
            contextEnvironmentVariables,
            ReadLaunchSettingsEnvironmentVariables(directory),
            additionalEnvironmentVariables,
            defaultEnvironment,
            includeLaunchProfileEnvironmentVariables,
            args: args);
    }

    internal static Dictionary<string, string> CreateGuestEnvironmentVariables(
        IDictionary<string, string> contextEnvironmentVariables,
        IDictionary<string, string>? launchProfileEnvironmentVariables,
        IDictionary<string, string>? additionalEnvironmentVariables = null,
        string? defaultEnvironment = null,
        bool includeLaunchProfileEnvironmentVariables = true,
        IReadOnlyDictionary<string, string?>? inheritedEnvironmentVariables = null,
        string[]? args = null)
    {
        var environmentVariables = new Dictionary<string, string>(contextEnvironmentVariables);

        MergeLaunchProfileEnvironmentVariables(
            launchProfileEnvironmentVariables,
            environmentVariables,
            includeLaunchProfileEnvironmentVariables);

        if (additionalEnvironmentVariables is not null)
        {
            foreach (var (key, value) in additionalEnvironmentVariables)
            {
                environmentVariables[key] = value;
            }
        }

        AppHostEnvironmentDefaults.ApplyEffectiveEnvironment(environmentVariables, defaultEnvironment, inheritedEnvironmentVariables, args);

        ForwardAppHostArguments(environmentVariables, args);

        return environmentVariables;
    }

    /// <summary>
    /// Publishes the arguments the CLI also passes on the guest process command line into
    /// <c>ASPIRE_APPHOST_ARGS</c>.
    /// </summary>
    /// <remarks>
    /// Python, TypeScript and Rust AppHosts read the process arguments themselves
    /// (<c>sys.argv[1:]</c>, <c>process.argv.slice(2)</c>, <c>std::env::args()</c>), so a builder
    /// created without arguments still observes <c>--operation publish</c>. A JVM cannot do the
    /// same: <c>main(String[])</c> is the only place those arguments exist, and
    /// <c>ProcessHandle.current().info().arguments()</c> reports the JVM's own arguments (options
    /// and main class) rather than the application's. Without this, a Java AppHost that calls
    /// <c>CreateBuilder()</c> instead of <c>CreateBuilder(args)</c> silently runs the application
    /// when the user asked to publish.
    ///
    /// Newline is the separator because it is the one character an argument never contains in
    /// practice, whereas spaces are common in paths.
    /// </remarks>
    private static void ForwardAppHostArguments(IDictionary<string, string> environmentVariables, string[]? args)
    {
        if (args is not { Length: > 0 })
        {
            return;
        }

        environmentVariables["ASPIRE_APPHOST_ARGS"] = string.Join('\n', args);
    }

    private static void MergeLaunchProfileEnvironmentVariables(
        IDictionary<string, string>? launchProfileEnvironmentVariables,
        IDictionary<string, string> environmentVariables,
        bool includeLaunchProfileEnvironmentVariables = true)
    {
        if (launchProfileEnvironmentVariables is not null)
        {
            foreach (var (key, value) in launchProfileEnvironmentVariables)
            {
                if (!includeLaunchProfileEnvironmentVariables && AppHostEnvironmentDefaults.IsEnvironmentVariableName(key))
                {
                    continue;
                }

                environmentVariables[key] = value;
            }
        }
    }

    private string? GetInheritedLaunchProfile(IDictionary<string, string> environmentVariables)
        => environmentVariables.TryGetValue(LaunchProfileEnvironmentVariableName, out var launchProfile)
            ? launchProfile
            : _environment.GetEnvironmentVariable(LaunchProfileEnvironmentVariableName);

    /// <summary>
    /// A launch profile as its source lists it.
    /// </summary>
    /// <param name="Name">The profile name.</param>
    /// <param name="Profile">The profile's URLs, environment, <c>commandName</c> and <c>commandLineArgs</c>.</param>
    internal sealed record LaunchProfileEntry(string Name, AspireConfigProfile Profile)
    {
        /// <summary>
        /// Gets whether the AppHost can run with this profile. <c>dotnet run</c> runs a C# AppHost only
        /// with a <c>Project</c> or <c>Executable</c> profile. An aspire.config.json profile usually has no
        /// <c>commandName</c>, so, as for the .NET projects an AppHost adds, a profile without one counts too.
        /// </summary>
        public bool IsSupported => Profile.CommandName is null or "Project" or "Executable";
    }

    /// <summary>
    /// Reads the environment of the launch profile the AppHost runs with: the profile named
    /// <paramref name="launchProfile"/>, or the first supported profile when none is named.
    /// </summary>
    /// <remarks>
    /// As <c>dotnet run</c> does for a C# AppHost, the environment names the profile in
    /// <c>DOTNET_LAUNCH_PROFILE</c>. Hosting uses it as the default launch profile of the
    /// .NET projects the AppHost adds.
    /// </remarks>
    /// <returns>The profile's environment, or <see langword="null"/> when there is no such profile.</returns>
    internal Dictionary<string, string>? ReadLaunchSettingsEnvironmentVariables(DirectoryInfo directory, string? launchProfile = null)
    {
        var profiles = ReadLaunchProfiles(directory, out var source);
        if (profiles is null)
        {
            return null;
        }

        if (SelectLaunchProfile(profiles, launchProfile, source, out _) is not { } selected)
        {
            _logger.LogDebug("No launch profile in {ConfigPath} can run the AppHost; running without a launch profile.", source);
            return null;
        }

        // Like dotnet run, name a profile selected by name as it was given, which can differ in casing.
        var profileName = string.IsNullOrEmpty(launchProfile) ? selected.Name : launchProfile;
        var profile = selected.Profile;
        var result = new Dictionary<string, string>
        {
            [LaunchProfileEnvironmentVariableName] = profileName
        };

        if (!string.IsNullOrEmpty(profile.ApplicationUrl))
        {
            result[KnownAspNetCoreConfigNames.Urls] = profile.ApplicationUrl;
        }

        if (profile.EnvironmentVariables is not null)
        {
            foreach (var (key, value) in profile.EnvironmentVariables)
            {
                // A C# AppHost that the CLI launches directly expands references such as %HOME%,
                // as Aspire does for the launch profiles of the .NET projects it starts.
                result[key] = ExpandEnvironmentVariables(value);
            }
        }

        _logger.LogDebug("Read {Count} environment variables from launch profile {LaunchProfile} in {ConfigPath}", result.Count, profileName, source);
        return result;
    }

    /// <summary>
    /// Gets the arguments the AppHost runs with: the arguments given to the CLI, or, when there are
    /// none, the <c>commandLineArgs</c> of the launch profile, as <c>dotnet run</c> uses them for a C# AppHost.
    /// </summary>
    /// <remarks>
    /// Like the profile's environment, the <c>commandLineArgs</c> have their environment variable
    /// references expanded, as when the CLI launches a C# AppHost directly.
    /// </remarks>
    internal string[] GetAppHostArguments(DirectoryInfo directory, string? launchProfile, string[] arguments)
    {
        if (arguments.Length > 0 ||
            ReadLaunchProfiles(directory, out var source) is not { } profiles ||
            SelectLaunchProfile(profiles, launchProfile, source, out _)?.Profile.CommandLineArgs is not { } commandLineArgs ||
            string.IsNullOrWhiteSpace(commandLineArgs))
        {
            return arguments;
        }

        return [.. CommandLineArgsParser.Parse(ExpandEnvironmentVariables(commandLineArgs))];
    }

    /// <summary>
    /// Replaces each <c>%NAME%</c> in <paramref name="value"/> with that variable of the CLI's environment,
    /// as <see cref="Environment.ExpandEnvironmentVariables(string)"/> does, and leaves references to unset
    /// variables as they are.
    /// </summary>
    private string ExpandEnvironmentVariables(string value)
    {
        if (!value.Contains('%'))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var index = 0;
        while (index < value.Length)
        {
            var start = value.IndexOf('%', index);
            var end = start < 0 ? -1 : value.IndexOf('%', start + 1);
            if (end < 0)
            {
                builder.Append(value, index, value.Length - index);
                break;
            }

            builder.Append(value, index, start - index);
            var name = value.Substring(start + 1, end - start - 1);
            if (name.Length > 0 && _environment.GetEnvironmentVariable(name) is { } variableValue)
            {
                builder.Append(variableValue);
                index = end + 1;
            }
            else
            {
                // The closing % may open the next reference, as with Environment.ExpandEnvironmentVariables.
                builder.Append('%').Append(name);
                index = end;
            }
        }

        return builder.ToString();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Without a name, this checks the profile an inherited <c>DOTNET_LAUNCH_PROFILE</c> selects, as
    /// a run does, so a stale inherited name fails before a running instance is stopped.
    /// </remarks>
    public string? GetLaunchProfileError(FileInfo appHostFile, string? launchProfile)
        => GetLaunchProfileError(
            appHostFile.Directory!,
            string.IsNullOrEmpty(launchProfile) ? _environment.GetEnvironmentVariable(LaunchProfileEnvironmentVariableName) : launchProfile);

    /// <summary>
    /// Checks that the AppHost can run with <paramref name="launchProfile"/>.
    /// </summary>
    /// <returns>The error to show, or <see langword="null"/> when no profile is named or the AppHost can run with it.</returns>
    internal string? GetLaunchProfileError(DirectoryInfo directory, string? launchProfile)
    {
        var profiles = ReadLaunchProfiles(directory, out var source);
        if (profiles is null)
        {
            return string.IsNullOrEmpty(launchProfile)
                ? null
                : string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileNoProfiles, launchProfile, AspireConfigFile.FileName);
        }

        SelectLaunchProfile(profiles, launchProfile, source, out var error);
        return error;
    }

    /// <summary>
    /// Selects a launch profile: the profile named <paramref name="requestedProfile"/>, ignoring casing,
    /// or, as <c>dotnet run</c> does for a C# AppHost, the first supported profile in file order when
    /// none is named.
    /// </summary>
    /// <remarks>
    /// A named profile that is unknown, matches several profiles or cannot run the AppHost is an error.
    /// That is deliberately stricter than <c>dotnet run</c>, which reports that the profile could not be
    /// applied and runs without one.
    /// </remarks>
    /// <param name="profiles">The profiles in file order.</param>
    /// <param name="requestedProfile">The profile to run with, if one is named.</param>
    /// <param name="source">The file the profiles come from, for the error.</param>
    /// <param name="error">The error to show when the named profile cannot be selected.</param>
    /// <returns>The selected profile, or <see langword="null"/> when there is none.</returns>
    internal static LaunchProfileEntry? SelectLaunchProfile(
        IReadOnlyList<LaunchProfileEntry> profiles,
        string? requestedProfile,
        string source,
        out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(requestedProfile))
        {
            // Like a C# AppHost, run without a profile when none of them can run the AppHost.
            return profiles.FirstOrDefault(p => p.IsSupported);
        }

        // Ignore casing as dotnet run does, and refuse a name that matches several profiles, even when
        // one of them matches exactly. The raw JSON keeps a name that is listed twice, so that counts too.
        var matches = profiles.Where(p => string.Equals(p.Name, requestedProfile, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1)
        {
            error = string.Format(
                CultureInfo.CurrentCulture,
                SharedCommandStrings.LaunchProfileAmbiguous,
                requestedProfile,
                source,
                string.Join(", ", matches.Select(p => p.Name)));
            return null;
        }

        if (matches is not [var match])
        {
            error = string.Format(
                CultureInfo.CurrentCulture,
                SharedCommandStrings.LaunchProfileNotFound,
                requestedProfile,
                source,
                string.Join(", ", profiles.Select(p => p.Name).Distinct(StringComparer.Ordinal)));
            return null;
        }

        if (!match.IsSupported)
        {
            // Refuse a named profile that cannot run the AppHost rather than run without a profile.
            error = string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileUnsupportedCommand, match.Name, source, match.Profile.CommandName);
            return null;
        }

        return match;
    }

    /// <summary>
    /// Reads the launch profiles, in file order, from aspire.config.json (which may be in a parent
    /// directory), or else, when there is no aspire.config.json, from the apphost.run.json that
    /// <see cref="AspireConfigFile.LoadOrCreate"/> would migrate next to a legacy
    /// .aspire/settings.json, or else from apphost.run.json or Properties/launchSettings.json next
    /// to the AppHost.
    /// </summary>
    /// <remarks>
    /// The launch profile is checked before the configuration is migrated, so the profiles the
    /// migration would bring along must count as well.
    /// </remarks>
    /// <returns>The profiles, or <see langword="null"/> when there are none.</returns>
    private List<LaunchProfileEntry>? ReadLaunchProfiles(DirectoryInfo directory, out string source)
    {
        var configDir = GetConfigDirectory(directory);
        source = Path.Combine(configDir.FullName, AspireConfigFile.FileName);
        if (File.Exists(source))
        {
            if (ReadLaunchProfilesFile(source, isAspireConfig: true) is { } profiles)
            {
                return profiles;
            }
        }
        else
        {
            // A legacy .aspire/settings.json migrates with the apphost.run.json next to it, but only
            // while there is no aspire.config.json: LoadOrCreate migrates nothing once it exists.
            var legacyApphostRunPath = Path.Combine(configDir.FullName, "apphost.run.json");
            if (File.Exists(legacyApphostRunPath) && HasLegacySettings(configDir) &&
                ReadLaunchProfilesFile(legacyApphostRunPath, isAspireConfig: false) is { } legacyProfiles)
            {
                _logger.LogDebug("Reading launch settings from {ConfigPath}", legacyApphostRunPath);
                source = legacyApphostRunPath;
                return legacyProfiles;
            }
        }

        // Fall back to apphost.run.json / launchSettings.json
        var apphostRunPath = Path.Combine(directory.FullName, "apphost.run.json");
        var launchSettingsPath = Path.Combine(directory.FullName, "Properties", "launchSettings.json");

        var configPath = File.Exists(apphostRunPath) ? apphostRunPath : launchSettingsPath;

        if (!File.Exists(configPath))
        {
            _logger.LogDebug("No aspire.config.json, apphost.run.json, or launchSettings.json found in {Path}", directory.FullName);
            return null;
        }

        _logger.LogDebug("Reading launch settings from {ConfigPath}", configPath);
        source = configPath;
        return ReadLaunchProfilesFile(configPath, isAspireConfig: false);
    }

    /// <summary>
    /// Reads the <c>profiles</c> of aspire.config.json, apphost.run.json or launchSettings.json from
    /// the raw JSON, so the profiles keep their file order.
    /// </summary>
    /// <remarks>
    /// aspire.config.json is read as <see cref="AspireConfigFile"/> reads it, with property names
    /// in any case.
    /// </remarks>
    /// <returns>The profiles, or <see langword="null"/> when the file has none or cannot be read.</returns>
    private List<LaunchProfileEntry>? ReadLaunchProfilesFile(string path, bool isAspireConfig)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), ConfigurationHelper.ParseOptions);
            if (document.RootElement.ValueKind is not JsonValueKind.Object ||
                GetProfilesElement(document.RootElement, ignoreCase: isAspireConfig) is not { } profilesElement)
            {
                return null;
            }

            var profiles = new List<LaunchProfileEntry>();
            foreach (var property in profilesElement.EnumerateObject())
            {
                if (property.Value.ValueKind is not JsonValueKind.Object)
                {
                    continue;
                }

                var profile = isAspireConfig
                    ? property.Value.Deserialize(JsonSourceGenerationContext.Default.AspireConfigProfile) ?? new AspireConfigProfile()
                    : AspireConfigFile.ReadApphostRunProfile(property.Value, _logger);
                profiles.Add(new LaunchProfileEntry(property.Name, profile));
            }

            return profiles.Count > 0 ? profiles : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to read launch profiles from {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Gets the <c>profiles</c> object of a launch settings file. As in deserialization, the last
    /// matching property wins.
    /// </summary>
    private static JsonElement? GetProfilesElement(JsonElement root, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        JsonElement? profiles = null;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "profiles", comparison))
            {
                profiles = property.Value;
            }
        }

        return profiles is { ValueKind: JsonValueKind.Object } ? profiles : null;
    }

    private bool HasLegacySettings(DirectoryInfo configDir)
    {
        try
        {
            return AspireJsonConfiguration.Load(configDir.FullName) is not null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to load legacy settings for launch profiles from {Directory}", configDir.FullName);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<int> PublishAsync(PublishContext context, CancellationToken cancellationToken)
    {
        var appHostFile = context.AppHostFile;
        var directory = appHostFile.Directory!;

        _logger.LogDebug("Publishing guest AppHost: {AppHostFile}", appHostFile.FullName);
        var startProjectContext = Activity.Current?.Context ?? default;

        try
        {
            // Step 1: Load config - source of truth for SDK version and packages
            var config = LoadConfiguration(directory);
            var integrations = await GetIntegrationReferencesAsync(config, directory, cancellationToken);
            var sdkVersion = GetPrepareSdkVersion(config);
            var appHostServerProject = await _appHostServerProjectFactory.CreateAsync(directory.FullName, appHostFile, cancellationToken);
            using var serverProjectLifetime = appHostServerProject as IDisposable;

            // Prepare the AppHost server (build for dev mode, restore for prebuilt)
            var (prepareSuccess, prepareOutput, _, needsCodeGen) = await PrepareAppHostServerAsync(appHostServerProject, sdkVersion, integrations, config.Channel, cancellationToken: cancellationToken);
            if (!prepareSuccess)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Set OutputCollector so PipelineCommandBase can display errors
                context.OutputCollector = prepareOutput;
                // Signal the backchannel completion source so the caller doesn't wait forever
                context.BackchannelCompletionSource?.TrySetException(
                    new AppHostStartupException(AppHostStartupPhase.Build, exitCode: null, innerException: null));
                return CliExitCodes.FailedToBuildArtifacts;
            }

            // Store output collector in context for exception handling
            context.OutputCollector = prepareOutput;

            // Read launch settings once and reuse them for both the temporary server and guest AppHost.
            var launchProfileEnvironmentVariables = ReadLaunchSettingsEnvironmentVariables(directory);
            // As `dotnet run --no-launch-profile` does for a C# AppHost, publish names no launch profile.
            launchProfileEnvironmentVariables?.Remove(LaunchProfileEnvironmentVariableName);
            var launchSettingsEnvVars = GetServerEnvironmentVariables(
                launchProfileEnvironmentVariables,
                defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
                includeLaunchProfileEnvironmentVariables: false,
                args: context.Arguments);
            launchSettingsEnvVars[KnownConfigNames.AspireHome] = _executionContext.AspireHomeDirectory.FullName;
            if (KnownFeatures.IsAppHostServerV2Enabled(config))
            {
                // The native server has no guest command line. Project the operation into its
                // session before bootstrap so neither publish nor inspect starts local workloads.
                launchSettingsEnvVars[NativeAppHostServerProject.OperationEnvironmentVariable] = GetNativePublishOperation(context.Arguments);
            }

            // Generate a backchannel socket path for CLI to connect to AppHost server
            var backchannelSocketPath = GetBackchannelSocketPath();

            // Pass the backchannel socket path to AppHost server so it opens a server
            launchSettingsEnvVars[KnownConfigNames.UnixSocketPath] = backchannelSocketPath;

            // Pass synthetic UserSecretsId so AppHost Server can read secrets set via 'aspire secret'
            launchSettingsEnvVars[KnownConfigNames.AspireUserSecretsId] = UserSecretsPathHelper.ComputeSyntheticUserSecretsId(appHostFile.FullName);
            if (context.EnvironmentVariables.TryGetValue(KnownConfigNames.AspireSecretsFile, out var aspireSecretsFile))
            {
                launchSettingsEnvVars[KnownConfigNames.AspireSecretsFile] = aspireSecretsFile;
            }
            if (context.EnvironmentVariables.TryGetValue(KnownConfigNames.InteractivityEnabled, out var interactivityEnabled))
            {
                launchSettingsEnvVars[KnownConfigNames.InteractivityEnabled] = interactivityEnabled;
            }

            var environmentVariables = CreateGuestEnvironmentVariables(
                context.EnvironmentVariables,
                launchProfileEnvironmentVariables,
                defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
                includeLaunchProfileEnvironmentVariables: false,
                args: context.Arguments);
            var hasNpmIntegrationHosts = integrations.Any(integration => integration.Source == IntegrationSource.Npm);
            if (hasNpmIntegrationHosts)
            {
                var bootstrapResult = await GenerateSdkAndInstallDependenciesAsync(
                    directory,
                    appHostFile,
                    appHostServerProject,
                    integrations,
                    config.SdkVersion,
                    launchSettingsEnvVars,
                    environmentVariables,
                    updateDependencies: false,
                    treatMissingJavaScriptToolAsWarning: false,
                    showProgress: false,
                    reportEmptyFailureError: false,
                    cancellationToken);
                if (bootstrapResult != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    context.BackchannelCompletionSource?.TrySetException(
                        new AppHostStartupException(AppHostStartupPhase.DependencyInstall, exitCode: null, innerException: null));
                    return bootstrapResult;
                }
            }

            if (!await RestoreIntegrationHostDependenciesAsync(integrations, showProgress: false, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // The restore failure details are logged; the pipeline command reports the failed phase.
                context.BackchannelCompletionSource?.TrySetException(
                    new AppHostStartupException(AppHostStartupPhase.DependencyInstall, exitCode: null, innerException: null));
                return CliExitCodes.FailedToBuildArtifacts;
            }

            // Step 2: Start the AppHost server process(it opens the backchannel for progress reporting)
            // Linked stop CTS is the only termination trigger we hand to the session.
            using var serverStopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var serverSession = _serverSessionFactory.Create(
                appHostServerProject,
                launchSettingsEnvVars,
                context.Debug,
                gracefulShutdownSignaler: null,
                shutdownService: null,
                isolateConsole: false,
                ownsProject: false,
                serverStopCts.Token);
            Task<int> serverCompletion;
            IAppHostRpcClient rpcClient;
            using (_profilingTelemetry.StartRunAppHostStartAppHostServer())
            {
                await serverSession.StartAsync();
                serverCompletion = serverSession.WaitForExitAsync();

                try
                {
                    // Step 3: Connect to server for RPC calls. The connection helper retries until
                    // the RPC socket is available and fails early if the server process exits — it
                    // races the connect against the server-exit signal, so a server that crashes on
                    // startup surfaces immediately (no fixed start-up delay to wait through).
                    rpcClient = await serverSession.GetRpcClientAsync(cancellationToken);

                    // Step 4: Generate code via RPC if needed
                    // This must happen before dependency installation because the generated
                    // code directory (.aspire/modules) may not exist yet (e.g., freshly cloned project)
                    // and dependency files (pylock.toml, requirements.txt) reference it.
                    if (needsCodeGen || hasNpmIntegrationHosts)
                    {
                        await GenerateCodeViaRpcAsync(
                            directory.FullName,
                            appHostFile,
                            rpcClient,
                            integrations,
                            cancellationToken: cancellationToken);
                    }

                    await EnsureRuntimeCreatedAsync(directory, rpcClient, cancellationToken);
                }
                catch (Exception) when (serverSession.HasServerExited == true && !cancellationToken.IsCancellationRequested)
                {
                    // The publish pipeline waits on the AppHost backchannel independently from this
                    // setup path. If the helper server exits before the guest AppHost can launch,
                    // fault that waiter immediately instead of letting it burn the full connection timeout.
                    // The pipeline command reports the failure and displays the context output, so
                    // point that output at the server's diagnostics before faulting the waiter. The
                    // process wait also drains redirected output, so wait before exposing the collector.
                    // serverSession is in an `await using` scope, so returning here disposes it.
                    var exitCode = await serverCompletion.ConfigureAwait(false);
                    context.OutputCollector = serverSession.Output;
                    context.BackchannelCompletionSource?.TrySetException(
                        new AppHostStartupException(AppHostStartupPhase.ProcessExited, exitCode, innerException: null));
                    return CliExitCodes.FailedToDotnetRunAppHost;
                }
                catch (Exception ex)
                {
                    // The backchannel connection is deferred until the guest AppHost launches
                    // (see StartBackchannelConnectionAfterGuestAppHostLaunchesAsync below), so on a
                    // setup failure here it was never started. Fault the completion source so the
                    // publish pipeline waiter doesn't burn the full connection timeout.
                    // The `await using` declaration above disposes the session on the rethrow.
                    context.BackchannelCompletionSource?.TrySetException(ex);
                    throw;
                }
            }
            var jsonRpcSocketPath = serverSession.SocketPath!;
            var appHostServerOutputCollector = serverSession.Output!;
            var authenticationToken = serverSession.AuthenticationToken;

            int guestExitCode;
            OutputCollector? guestOutput;
            var guestAppHostLaunched = false;
            using (var guestStartupActivity = _profilingTelemetry.StartRunAppHostStartGuestAppHost(_resolvedLanguage.LanguageId))
            {
                // Step 5: Install dependencies if needed (using GuestRuntime)
                // npm integration hosts already required installation during SDK bootstrapping.
                var installResult = hasNpmIntegrationHosts ? 0 : await InstallDependenciesAsync(
                        directory,
                        rpcClient,
                        environmentVariables,
                        updateDependencies: false,
                        treatMissingJavaScriptToolAsWarning: false,
                        showProgress: false,
                        reportEmptyFailureError: false,
                        cancellationToken);
                if (installResult != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    context.BackchannelCompletionSource?.TrySetException(
                        new AppHostStartupException(AppHostStartupPhase.DependencyInstall, exitCode: null, innerException: null));

                    serverStopCts.Cancel();

                    return installResult;
                }

                environmentVariables[KnownConfigNames.AspireHome] = _executionContext.AspireHomeDirectory.FullName;
                environmentVariables["REMOTE_APP_HOST_SOCKET_PATH"] = jsonRpcSocketPath;
                environmentVariables["ASPIRE_PROJECT_DIRECTORY"] = directory.FullName;
                environmentVariables["ASPIRE_APPHOST_FILEPATH"] = appHostFile.FullName;
                environmentVariables[KnownConfigNames.RemoteAppHostToken] = authenticationToken;

                // Step 6: Execute the guest apphost for publishing
                // Pass the publish arguments (e.g., --operation publish --step deploy)
                Task StartBackchannelConnectionAfterGuestAppHostLaunchesAsync()
                {
                    if (context.BackchannelCompletionSource is not null)
                    {
                        _ = StartBackchannelConnectionAsync(
                            serverSession,
                            backchannelSocketPath,
                            context.BackchannelCompletionSource,
                            enableHotReload: false,
                            startProjectContext,
                            cancellationToken,
                            onServerFailure: output => context.OutputCollector = output);
                    }

                    return Task.CompletedTask;
                }

                (guestExitCode, guestOutput) = await ExecuteGuestAppHostForPublishAsync(
                    appHostFile,
                    directory,
                    environmentVariables,
                    context.Arguments,
                    context.NoBuild,
                    rpcClient,
                    output => context.OutputCollector = output,
                    () =>
                    {
                        guestAppHostLaunched = true;
                        return StartBackchannelConnectionAfterGuestAppHostLaunchesAsync();
                    },
                    cancellationToken);
            }

            // ProcessGuestLauncher returns the process exit code after cancellation has killed the
            // guest, so distinguish that teardown from an AppHost startup failure.
            cancellationToken.ThrowIfCancellationRequested();

            if (guestExitCode != 0)
            {
                _logger.LogError("{Language} apphost exited with code {ExitCode}", DisplayName, guestExitCode);

                // Before the backchannel handshake, the pipeline command owns failure reporting: it
                // displays the context output and the failed phase once. Point the context output at
                // the guest's diagnostics before faulting the waiter, because its continuation can
                // run synchronously. After the handshake the pipeline only sees the exit code, so the
                // guest output is displayed here.
                var reportedByPipeline = false;
                if (context.BackchannelCompletionSource is { Task.IsCompleted: false } backchannelCompletionSource)
                {
                    if (guestOutput is not null)
                    {
                        context.OutputCollector = guestOutput;
                    }

                    var phase = guestAppHostLaunched ? AppHostStartupPhase.ProcessExited : AppHostStartupPhase.Build;
                    reportedByPipeline = backchannelCompletionSource.TrySetException(
                        new AppHostStartupException(phase, guestAppHostLaunched ? guestExitCode : null, innerException: null));
                }

                if (!reportedByPipeline && guestOutput is not null)
                {
                    _interactionService.DisplayLines(guestOutput.GetLines());
                }

                // Kill the AppHost server since the apphost failed
                serverStopCts.Cancel();

                return guestExitCode;
            }

            // Kill the server after the guest apphost exits
            serverStopCts.Cancel();

            await serverCompletion.WaitAsync(cancellationToken);

            // The guest apphost's publish result determines command success.
            // The helper server may be terminated by the CLI as part of normal cleanup,
            // which can yield a non-zero process exit code on Unix-like systems.
            return guestExitCode;
        }
        catch (OperationCanceledException)
        {
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish {Language} AppHost", DisplayName);

            // When the pipeline command is still waiting for the backchannel, it reports this
            // exception itself; displaying it here too would report the same failure twice. The
            // setup path may already have faulted the waiter with this exception before rethrowing.
            var reportedByPipeline = context.BackchannelCompletionSource is { } backchannelCompletionSource
                && (backchannelCompletionSource.TrySetException(ex) || ReferenceEquals(backchannelCompletionSource.Task.Exception?.InnerException, ex));
            if (!reportedByPipeline)
            {
                _interactionService.DisplayError($"Failed to publish {DisplayName} AppHost: {ex.Message}");
            }

            return CliExitCodes.FailedToDotnetRunAppHost;
        }
    }

    private static string GetNativePublishOperation(string[] arguments)
    {
        // Pipeline inspection appends "--operation inspect" (or "--operation=inspect").
        // Pass-through arguments must never turn a publish/deploy server into run mode.
        for (var i = arguments.Length - 1; i >= 0; i--)
        {
            if (arguments[i].StartsWith("--operation=", StringComparison.Ordinal))
            {
                return arguments[i]["--operation=".Length..] == "inspect" ? "inspect" : "publish";
            }
            if (arguments[i] == "--operation" && i + 1 < arguments.Length)
            {
                return arguments[i + 1] == "inspect" ? "inspect" : "publish";
            }
        }

        return "publish";
    }

    /// <summary>
    /// Gets the backchannel socket path for CLI communication.
    /// </summary>
    private static string GetBackchannelSocketPath()
    {
        return CliPathHelper.CreateUnixDomainSocketPath("cli.sock");
    }

    /// <summary>
    /// Copies the AppHost server's captured output into <see cref="AppHostProjectContext.OutputCollector"/>
    /// so RunCommand's post-failure UX (which only reads from context.OutputCollector) can surface
    /// server-side diagnostics like DCP model validation errors. The build/run collector lives on the
    /// context and is the canonical place for AppHost output; the server's collector is internal to
    /// AppHostServerSession and isn't otherwise visible to commands.
    /// </summary>
    private static void MergeServerOutputIntoContextCollector(AppHostProjectContext context, OutputCollector serverOutput)
    {
        if (context.OutputCollector is not { } target || ReferenceEquals(target, serverOutput))
        {
            return;
        }

        foreach (var (stream, line) in serverOutput.GetLines())
        {
            if (stream == OutputLineStream.StdErr)
            {
                target.AppendError(line);
            }
            else
            {
                target.AppendOutput(line);
            }
        }
    }

    /// <summary>
    /// Starts connecting to the AppHost server's backchannel server.
    /// </summary>
    private async Task StartBackchannelConnectionAsync(
        IAppHostServerSession serverSession,
        string socketPath,
        TaskCompletionSource<IAppHostCliBackchannel> backchannelCompletionSource,
        bool enableHotReload,
        ActivityContext parentContext,
        CancellationToken cancellationToken,
        Action<OutputCollector>? onServerFailure)
    {
        var connectionTimeout = AppHostStartupTimeout.GetBackchannelConnectionTimeout(_configuration);

        using var activity = _profilingTelemetry.StartBackchannelConnect(socketPath, parentContext, enableHotReload, retryCount: 0);
        var startTime = DateTimeOffset.UtcNow;
        var connectionAttempts = 0;

        _logger.LogDebug("Starting backchannel connection to AppHost server at {SocketPath}", socketPath);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _logger.LogTrace("Attempting to connect to AppHost server backchannel at {SocketPath} (attempt {Attempt})", socketPath, connectionAttempts);
                if (connectionAttempts == 0 || connectionAttempts % 10 == 0)
                {
                    activity.AddBackchannelConnectAttemptEvent(connectionAttempts);
                }
                // Pass enableHotReload as autoReconnect - the backchannel will handle reconnection internally
                await _backchannel.ConnectAsync(socketPath, autoReconnect: enableHotReload, retryCount: connectionAttempts, cancellationToken).ConfigureAwait(false);
                activity.SetBackchannelRetryCount(connectionAttempts);
                activity.AddBackchannelConnectedEvent();
                backchannelCompletionSource.TrySetResult(_backchannel);
                _logger.LogDebug("Connected to AppHost server backchannel at {SocketPath}", socketPath);
                return;
            }
            catch (SocketException ex) when (serverSession.HasServerExited == true && !cancellationToken.IsCancellationRequested)
            {
                // The process wait also drains redirected output; don't fault the pipeline before
                // the helper's final diagnostics have reached its output collector.
                await serverSession.WaitForExitAsync().ConfigureAwait(false);
                var exitCode = serverSession.TryGetServerExitCode();
                // Log at Debug level - this is expected when AppHost crashes during startup.
                // The real error is in the AppHost output, not this connection-level detail.
                if (exitCode is { } knownExitCode)
                {
                    _logger.LogDebug("AppHost server process has exited with code {ExitCode}. Unable to connect to backchannel at {SocketPath}", knownExitCode, socketPath);
                }
                else
                {
                    _logger.LogDebug("AppHost server process has exited before its exit code was available. Unable to connect to backchannel at {SocketPath}", socketPath);
                }

                var message = exitCode switch
                {
                    CliExitCodes.Success => "The AppHost server process exited",
                    { } nonZeroExitCode => $"The AppHost server process exited unexpectedly with exit code {nonZeroExitCode}",
                    null => "The AppHost server process exited unexpectedly"
                };
                if (serverSession.Output is { } serverOutput)
                {
                    onServerFailure?.Invoke(serverOutput);
                }

                var backchannelException = new FailedToConnectBackchannelConnection(
                    message,
                    ex,
                    exitCode,
                    requiresProcessOutputDrain: false);
                activity.SetError(backchannelException);
                backchannelCompletionSource.TrySetException(backchannelException);
                return;
            }
            catch (SocketException)
            {
                var waitingFor = DateTimeOffset.UtcNow - startTime;

                // The AppHost server cannot open this backchannel until the guest has executed its
                // builder. Use the outer startup budget so an extension-managed debugger can remain
                // paused before builder creation without the guest path tearing down the session first.
                if (waitingFor > connectionTimeout)
                {
                    _logger.LogError("Timed out waiting for AppHost server to start after {Timeout} seconds", connectionTimeout.TotalSeconds);
                    var timeoutException = new TimeoutException($"Timed out waiting for AppHost server to start after {connectionTimeout.TotalSeconds} seconds. Check the debug logs for more details.");
                    activity.SetError(timeoutException);
                    backchannelCompletionSource.TrySetException(timeoutException);
                    return;
                }

                // Slow down polling after 10 seconds
                if (waitingFor > TimeSpan.FromSeconds(10))
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // User cancellation (Ctrl+C) is tearing down the run; appHostSystemToken is linked
                // to it. Leave the backchannel completion source pending rather than faulting it:
                // faulting here would trip the IsFaulted continuation in RunAppHostAsync, which sets
                // internalFaultCode = FailedToDotnetRunAppHost and would surface a run *failure*
                // instead of the normal Cancelled (130). The outer run loop observes the same token
                // and returns cancellation on its own.
                _logger.LogDebug("Backchannel connection to AppHost server cancelled during shutdown.");
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to connect to AppHost server backchannel");
                activity.SetError(ex);
                backchannelCompletionSource.TrySetException(ex);
                return;
            }
            finally
            {
                connectionAttempts++;
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> AddPackageAsync(AddPackageContext context, CancellationToken cancellationToken)
    {
        var directory = context.AppHostFile.Directory;
        if (directory is null)
        {
            return false;
        }

        // Load config - source of truth for SDK version and packages
        var config = LoadConfiguration(directory);

        // Update configuration with the new package
        config.AddOrUpdatePackage(context.PackageId, context.PackageVersion);

        // Build and regenerate SDK code with the new package
        var requestedChannel = context.RequestedChannel ?? config.Channel;
        var regenerateSuccess = await BuildAndGenerateSdkAsync(
            directory,
            context.AppHostFile,
            config,
            requestedChannel,
            updateDependencies: true,
            context.Source,
            context.SourcePackagePattern,
            cancellationToken);
        if (!regenerateSuccess)
        {
            return false;
        }

        SaveConfiguration(config, directory);
        return true;
    }

    /// <inheritdoc />
    public async Task<UpdatePackagesResult> UpdatePackagesAsync(UpdatePackagesContext context, CancellationToken cancellationToken)
    {
        var directory = context.AppHostFile.Directory;
        if (directory is null)
        {
            return new UpdatePackagesResult { UpdatesApplied = false };
        }

        // Load config - source of truth for SDK version and packages
        var config = LoadConfiguration(directory);

        // Find updates for SDK version and packages
        string? newSdkVersion = null;
        ExceptionDispatchInfo? updateCheckFailure = null;
        var updates = await _interactionService.ShowDynamicStatusAsync(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.AnalyzeProjectFormat, context.AppHostFile.Name),
            async (report, _supportsStyledStatus) =>
            {
                var packageUpdates = new List<(string PackageId, string CurrentVersion, string NewVersion)>();

                // Check for SDK version update (silently - it's an implementation detail)
                try
                {
                    var latestSdkPackage = await context.Channel.GetLatestGuestAppHostSdkPackageAsync(directory, cancellationToken);

                    if (latestSdkPackage is not null && latestSdkPackage.Version != config.SdkVersion)
                    {
                        newSdkVersion = latestSdkPackage.Version;
                    }
                }
                catch (Exception ex)
                {
                    updateCheckFailure ??= ExceptionDispatchInfo.Capture(ex);
                    _logger.LogWarning(ex, "Failed to check for SDK version updates");
                }

                // Check for package updates. Only NuGet entries with an explicit version
                // are candidates — SDK-version shortcuts (Version is null) are tracked via
                // the SDK update check above, and project/npm entries aren't NuGet at all.
                if (config.Packages is not null)
                {
                    foreach (var (packageId, entry) in config.Packages)
                    {
                        if (entry.Source != IntegrationSource.Nuget || entry.Version is null)
                        {
                            continue;
                        }

                        var currentVersion = entry.Version;
                        report(string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CheckingPackageFormat, packageId));
                        try
                        {
                            var packages = await context.Channel.GetPackagesAsync(packageId, directory, cancellationToken);
                            var latestPackage = packages
                                .Where(p => SemVersion.TryParse(p.Version, SemVersionStyles.Strict, out _))
                                .OrderByDescending(p => SemVersion.Parse(p.Version, SemVersionStyles.Strict), SemVersion.PrecedenceComparer)
                                .FirstOrDefault();

                            if (latestPackage is not null && latestPackage.Version != currentVersion)
                            {
                                packageUpdates.Add((packageId, currentVersion, latestPackage.Version));
                            }
                        }
                        catch (Exception ex)
                        {
                            updateCheckFailure ??= ExceptionDispatchInfo.Capture(ex);
                            _logger.LogWarning(ex, "Failed to check for updates to package {PackageId}", packageId);
                        }
                    }
                }

                return packageUpdates;
            });

        var explicitChannelName = context.Channel.ShouldPersistChannelName() ? context.Channel.Name : null;
        // Determine if this restore involves a change from a previously persisted channel selection in the Aspire config to a new channel selection.
        var persistedChannelSelectionChanged =
            (context.Channel.Type is PackageChannelType.Explicit &&
                string.Equals(context.Channel.Name, PackageChannelNames.Stable, StringComparisons.ChannelName) &&
                config.Channel is not null) ||
            (explicitChannelName is not null &&
                !string.Equals(config.Channel, explicitChannelName, StringComparisons.CliInputOrOutput));

        var hasProjectUpdates = updates.Count > 0 || newSdkVersion is not null;
        if (persistedChannelSelectionChanged && updateCheckFailure is not null)
        {
            // A channel transition changes the restore policy as well as version selection.
            // Do not persist a partial transition when any package version could not be evaluated.
            updateCheckFailure.Throw();
        }

        if (!hasProjectUpdates && context.AdditionalUpdateSteps.Count == 0 && !persistedChannelSelectionChanged)
        {
            _interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, UpdateCommandStrings.ProjectUpToDateMessage);
            return new UpdatePackagesResult { UpdatesApplied = false };
        }

        if (hasProjectUpdates || context.AdditionalUpdateSteps.Count > 0)
        {
            // Display pending updates
            _interactionService.DisplayEmptyLine();
            if (newSdkVersion is not null)
            {
                _interactionService.DisplayMessage(KnownEmojis.Package, $"[bold yellow]Aspire SDK[/] [bold green]{config.SdkVersion.EscapeMarkup()}[/] to [bold green]{newSdkVersion.EscapeMarkup()}[/]", allowMarkup: true);
            }
            foreach (var (packageId, currentVersion, newVersion) in updates)
            {
                _interactionService.DisplayMessage(KnownEmojis.Package, $"[bold yellow]{packageId.EscapeMarkup()}[/] [bold green]{currentVersion.EscapeMarkup()}[/] to [bold green]{newVersion.EscapeMarkup()}[/]", allowMarkup: true);
            }
            foreach (var step in context.AdditionalUpdateSteps)
            {
                _interactionService.DisplayMessage(KnownEmojis.Package, step.GetFormattedDisplayText(), allowMarkup: true);
            }
            _interactionService.DisplayEmptyLine();

            // Confirm with user
            if (!await _interactionService.PromptConfirmAsync(UpdateCommandStrings.PerformUpdatesPrompt, context.ConfirmBinding, cancellationToken: cancellationToken))
            {
                return new UpdatePackagesResult { UpdatesApplied = false };
            }
        }

        // Apply updates to settings.json
        if (newSdkVersion is not null)
        {
            config.SdkVersion = newSdkVersion;
        }
        // Non-stable explicit channels are persisted because their source policy must be
        // reproducible. Selecting the explicit stable channel clears any previous pin so the
        // project returns to the ambient stable source policy without persisting "stable".
        if (persistedChannelSelectionChanged)
        {
            config.Channel = explicitChannelName;
        }
        foreach (var (packageId, _, newVersion) in updates)
        {
            config.AddOrUpdatePackage(packageId, newVersion);
        }
        if (hasProjectUpdates || persistedChannelSelectionChanged)
        {
            // Regeneration also installs guest dependencies. Complete it before saving
            // config or editing CLI pins so failure leaves both update plans unapplied.
            _interactionService.DisplayEmptyLine();
            await _interactionService.ShowStatusAsync(
                UpdateCommandStrings.RegeneratingSdkCode,
                async () =>
                {
                    var requestedChannel = context.Channel.Type is PackageChannelType.Explicit
                        ? context.Channel.Name
                        : config.Channel;
                    var regenerateSuccess = await BuildAndGenerateSdkAsync(
                        directory,
                        context.AppHostFile,
                        config,
                        requestedChannel,
                        updateDependencies: true,
                        packageSourceOverridePattern: null,
                        cancellationToken: cancellationToken);

                    if (!regenerateSuccess)
                    {
                        throw new ProjectUpdaterException(string.Format(
                            CultureInfo.CurrentCulture,
                            UpdateCommandStrings.FailedToRegenerateSdkAfterUpdateFormat,
                            context.AppHostFile.FullName));
                    }

                    return 0;
                });

            SaveConfiguration(config, directory);
        }

        foreach (var step in context.AdditionalUpdateSteps)
        {
            await step.Callback();
        }

        if (hasProjectUpdates || persistedChannelSelectionChanged)
        {
            _interactionService.DisplayMessage(KnownEmojis.Package, UpdateCommandStrings.RegeneratedSdkCode);
        }

        _interactionService.DisplayEmptyLine();
        _interactionService.DisplaySuccess(UpdateCommandStrings.UpdateSuccessfulMessage);

        return new UpdatePackagesResult { UpdatesApplied = true };
    }

    /// <inheritdoc />
    public async Task<RunningInstanceResult> FindAndStopRunningInstanceAsync(FileInfo appHostFile, DirectoryInfo homeDirectory, CancellationToken cancellationToken)
    {
        // For guest projects, we use the AppHost server's path to compute the socket path
        // The AppHost server is created in a subdirectory of the guest apphost directory
        var directory = appHostFile.Directory;
        if (directory is null)
        {
            return RunningInstanceResult.NoRunningInstance; // No directory, nothing to check
        }

        var genericAppHostPath = _appHostServerProjectFactory.GetInstanceIdentifier(directory.FullName);

        // Find matching sockets for this AppHost
        var matchingSockets = AppHostSocketManager.FindSockets(
            genericAppHostPath,
            homeDirectory.FullName,
            Environment.ProcessId,
            _logger);

        // Check if any socket files exist
        if (matchingSockets.Count == 0)
        {
            return RunningInstanceResult.NoRunningInstance; // No running instance, continue
        }

        // Stop all running instances
        var stopTasks = matchingSockets.Select(socket =>
            _runningInstanceManager.StopRunningInstanceAsync(socket, cancellationToken));
        var results = await Task.WhenAll(stopTasks);
        return results.All(r => r) ? RunningInstanceResult.InstanceStopped : RunningInstanceResult.StopFailed;
    }

    /// <summary>
    /// Generates SDK code by calling the AppHost server's generateCode RPC method.
    /// </summary>
    private async Task GenerateCodeViaRpcAsync(
        string appPath,
        FileInfo? appHostFile,
        IAppHostRpcClient rpcClient,
        IEnumerable<IntegrationReference> integrations,
        string? targetSdkVersion = null,
        CancellationToken cancellationToken = default)
    {
        var integrationsList = integrations.ToList();

        // Use CodeGenerator (e.g., "TypeScript") not LanguageId (e.g., "typescript/nodejs")
        // The code generator is registered by its Language property, not the runtime ID
        var codeGenerator = _resolvedLanguage.CodeGenerator;

        WarnIfCliSdkVersionSkew(appPath, targetSdkVersion);

        _logger.LogDebug("Generating {CodeGenerator} code via RPC for {Count} packages", codeGenerator, integrationsList.Count);

        // Use the typed RPC method
        Dictionary<string, string> files;
        try
        {
            files = await rpcClient.GenerateCodeAsync(codeGenerator, cancellationToken);
        }
        catch (AppHostCodeGenerationException ex)
        {
            RenderCodeGenerationFailure(ex);
            throw;
        }

        var outputPath = Path.Combine(appPath, LanguageInfo.GeneratedFolderName);
        // Legacy TypeScript AppHosts (`apphost.ts`) still import generated files from
        // `./.modules/aspire.js`. When that scaffold shape is detected, convert the
        // generated `.mts/.mjs` outputs back to `.ts/.js` AND write them to the legacy
        // `.modules/` folder so the existing import paths resolve.
        if (ShouldEmitLegacyTypeScriptGeneratedFiles(appPath, appHostFile))
        {
            files = ConvertGeneratedFilesForLegacyTypeScriptAppHost(files);
            outputPath = Path.Combine(appPath, LanguageInfo.LegacyGeneratedFolderName);

            // Nudge the user toward the modern `apphost.mts` layout. The legacy layout keeps
            // working, so this is a single, non-blocking warning that points at `aspire update --migrate`.
            _interactionService.DisplayWarning(
                $"[yellow]{Markup.Escape(ErrorStrings.LegacyTypeScriptAppHostWarning)}[/]",
                allowMarkup: true);
        }

        // Write generated files to the output directory
        Directory.CreateDirectory(outputPath);

        var writtenCount = 0;
        foreach (var (fileName, content) in files)
        {
            var filePath = Path.Combine(outputPath, fileName);
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (await WriteGeneratedFileAsync(filePath, content, _resolvedLanguage.PreserveUnchangedGeneratedFiles, cancellationToken))
            {
                writtenCount++;
            }
        }

        // Write generation hash for caching
        SaveGenerationHash(outputPath, integrationsList);

        await PruneObsoleteGeneratedFilesAsync(outputPath, files.Keys, cancellationToken);

        _logger.LogInformation("Generated {Count} {CodeGenerator} files in {Path} ({WrittenCount} changed)",
            files.Count, codeGenerator, outputPath, writtenCount);
    }

    /// <summary>
    /// Writes a generated file, skipping the write when <paramref name="preserveUnchangedFiles" /> is
    /// set and the content already on disk is identical.
    /// </summary>
    /// <remarks>
    /// The generated SDK is hundreds of files and is regenerated on every launch, but its content is
    /// identical from one launch to the next unless the app model changed. See
    /// <see cref="GeneratedFileWriter" /> for why leaving those timestamps alone matters.
    /// <para>
    /// Only languages that compile the generated sources in place opt in, via
    /// <see cref="LanguageInfo.PreserveUnchangedGeneratedFiles" />. A language that installs them into
    /// an environment first cannot: uv reuses its cached build of <c>.aspire/modules</c> when the
    /// sources have not changed, so leaving an unchanged file alone leaves the Python AppHost importing
    /// a stale install of the SDK.
    /// </para>
    /// </remarks>
    /// <returns><see langword="true" /> when the file was written.</returns>
    internal static async Task<bool> WriteGeneratedFileAsync(string filePath, string content, bool preserveUnchangedFiles, CancellationToken cancellationToken)
    {
        if (preserveUnchangedFiles)
        {
            return await GeneratedFileWriter.WriteIfChangedAsync(filePath, content, cancellationToken);
        }

        await File.WriteAllTextAsync(filePath, content, cancellationToken);
        return true;
    }

    internal static Dictionary<string, string> ConvertGeneratedFilesForLegacyTypeScriptAppHost(Dictionary<string, string> files)
    {
        var convertedFiles = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (fileName, content) in files)
        {
            var convertedFileName = fileName switch
            {
                "aspire.mts" => "aspire.ts",
                "base.mts" => "base.ts",
                "transport.mts" => "transport.ts",
                _ => fileName
            };

            convertedFiles[convertedFileName] = convertedFileName.EndsWith(".ts", StringComparison.Ordinal)
                ? content
                    .Replace(".mjs", ".js", StringComparison.Ordinal)
                    .Replace("aspire.mts", "aspire.ts", StringComparison.Ordinal)
                    .Replace("base.mts", "base.ts", StringComparison.Ordinal)
                    .Replace("transport.mts", "transport.ts", StringComparison.Ordinal)
                : content;
        }

        return convertedFiles;
    }

    private bool ShouldEmitLegacyTypeScriptGeneratedFiles(string appPath, FileInfo? appHostFile)
    {
        if (!TypeScriptAppHostToolchainResolver.IsTypeScriptLanguage(_resolvedLanguage))
        {
            return false;
        }

        return appHostFile is not null
            ? LegacyTypeScriptAppHost.IsLegacyAppHostFile(appHostFile)
            : LegacyTypeScriptAppHost.IsLegacyLayout(appPath);
    }

    /// <summary>
    /// Emits an informational pre-flight warning when the installed CLI is older than the
    /// SDK used for code generation, or when unparseable versions differ.
    /// </summary>
    private void WarnIfCliSdkVersionSkew(string appPath, string? targetSdkVersion = null)
    {
        try
        {
            var cliVersion = _executionContext.IdentitySdkVersion;

            // During an update the on-disk config is stale. Compare against the SDK that
            // code generation will actually use, not the version about to be overwritten.
            var sdkVersion = targetSdkVersion;
            if (sdkVersion is null)
            {
                var configDir = ConfigurationHelper.GetConfigRootDirectory(new DirectoryInfo(appPath));
                sdkVersion = AspireConfigFile.Load(configDir.FullName)?.SdkVersion;
            }

            if (string.IsNullOrWhiteSpace(sdkVersion))
            {
                return;
            }

            if (!ShouldWarnAboutCliSdkVersionSkew(cliVersion, sdkVersion))
            {
                return;
            }

            var message = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                ErrorStrings.CodegenVersionSkewWarning,
                cliVersion,
                sdkVersion);
            _interactionService.DisplayWarning($"[yellow]{Markup.Escape(message)}[/]", allowMarkup: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to evaluate CLI/SDK version skew prior to code generation.");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the CLI has lower SemVer precedence than the SDK,
    /// ignoring build metadata. Unparseable versions fall back to case-insensitive inequality.
    /// </summary>
    internal static bool ShouldWarnAboutCliSdkVersionSkew(string cliVersion, string sdkVersion)
    {
        if (!SemVersion.TryParse(NormalizeVersion(cliVersion), SemVersionStyles.Any, out var cli) ||
            !SemVersion.TryParse(NormalizeVersion(sdkVersion), SemVersionStyles.Any, out var sdk))
        {
            return !string.Equals(cliVersion, sdkVersion, StringComparison.OrdinalIgnoreCase);
        }

        return SemVersion.ComparePrecedence(cli, sdk) < 0;
    }

    internal static string NormalizeVersion(string version)
    {
        var plusIndex = version.IndexOf('+');
        return plusIndex > 0 ? version[..plusIndex] : version;
    }

    /// <summary>
    /// Renders a <see cref="AppHostCodeGenerationException"/> to the user with .NET-specific
    /// details tiered behind <c>--debug</c> so that polyglot AppHost authors aren't confronted
    /// with C#/CLR jargon by default. The full structured payload is always written to the debug
    /// log file via the logger's <c>LogDebug</c> call regardless of mode.
    /// </summary>
    private void RenderCodeGenerationFailure(AppHostCodeGenerationException exception)
    {
        var summary = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            ErrorStrings.CodegenIncompatibleSdkSummary,
            DisplayName);
        _interactionService.DisplayError(summary);

        var hint = exception.Diagnostic.RemediationHint;
        if (!string.IsNullOrWhiteSpace(hint))
        {
            _interactionService.DisplayMessage(KnownEmojis.Information, $"[grey]{Markup.Escape(hint!)}[/]", allowMarkup: true);
        }

        _logger.LogDebug(
            "Code generation failed. OriginalExceptionType={OriginalExceptionType}, TypeName={TypeName}, MemberName={MemberName}, RuntimeAspireHostingVersion={RuntimeVersion}, LoadedAssemblies={LoadedCount}",
            exception.Diagnostic.OriginalExceptionType,
            exception.Diagnostic.TypeName ?? "<none>",
            exception.Diagnostic.MemberName ?? "<none>",
            exception.Diagnostic.RuntimeAspireHostingVersion ?? "<none>",
            exception.Diagnostic.LoadedAssemblies.Count);
        _logger.LogDebug(
            "Code generation diagnostic payload: {DiagnosticPayload}",
            JsonSerializer.Serialize(
                exception.Diagnostic,
                BackchannelJsonSerializerContext.Default.AppHostCodeGenerationDiagnostic));

        if (!_executionContext.DebugMode)
        {
            _interactionService.DisplayMessage(KnownEmojis.Information, $"[grey]{Markup.Escape(ErrorStrings.CodegenDebugHint)}[/]", allowMarkup: true);
            return;
        }

        _interactionService.DisplayMessage(KnownEmojis.Microscope, $"[grey]{Markup.Escape(ErrorStrings.CodegenDebugHeader)}[/]", allowMarkup: true);
        var diagnostic = exception.Diagnostic;
        if (!string.IsNullOrWhiteSpace(diagnostic.OriginalExceptionType))
        {
            _interactionService.DisplayPlainText($"   Exception: {diagnostic.OriginalExceptionType}");
        }
        if (!string.IsNullOrWhiteSpace(diagnostic.TypeName))
        {
            _interactionService.DisplayPlainText($"   Type: {diagnostic.TypeName}");
        }
        if (!string.IsNullOrWhiteSpace(diagnostic.MemberName))
        {
            _interactionService.DisplayPlainText($"   Member: {diagnostic.MemberName}");
        }
        if (!string.IsNullOrWhiteSpace(diagnostic.RuntimeAspireHostingVersion))
        {
            _interactionService.DisplayPlainText($"   Runtime Aspire.Hosting: {diagnostic.RuntimeAspireHostingVersion}");
        }
        foreach (var assembly in diagnostic.LoadedAssemblies)
        {
            var version = assembly.InformationalVersion ?? "<unknown>";
            _interactionService.DisplayPlainText($"   • {assembly.Name} {version}");
        }
    }

    /// <summary>
    /// Saves a hash of the integrations to avoid regenerating code unnecessarily.
    /// When project references are present, the hash is always unique to force regeneration
    /// since project outputs are mutable.
    /// </summary>
    /// <summary>
    /// Deletes generated files a previous generation wrote that the current one no longer produces,
    /// and records the current set for the next run.
    /// </summary>
    /// <remarks>
    /// Removing a package from <c>aspire.config.json</c>, or renaming a resource type, changes which
    /// files the generator emits. Without pruning the old ones stay on disk, and for languages that
    /// compile the generated sources in place that is not merely untidy: <c>javac</c> compiles
    /// everything under the source root, so a leftover file referencing a type that no longer exists
    /// fails the AppHost build outright, with an error pointing at generated code the user never wrote.
    /// <para>
    /// Only paths a previous run recorded in the manifest are eligible, so a file Aspire did not write
    /// is never deleted - including on the first run, when no manifest exists yet. A failure to delete
    /// or to write the manifest is not fatal: the worst case is the stale file surviving, which is the
    /// behaviour before this existed.
    /// </para>
    /// </remarks>
    internal static async Task PruneObsoleteGeneratedFilesAsync(
        string outputPath,
        IEnumerable<string> generatedRelativePaths,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(outputPath, GeneratedManifestFileName);
        var current = new HashSet<string>(generatedRelativePaths.Select(NormalizeManifestPath), StringComparer.Ordinal);

        if (File.Exists(manifestPath))
        {
            try
            {
                foreach (var line in await File.ReadAllLinesAsync(manifestPath, cancellationToken).ConfigureAwait(false))
                {
                    var recorded = line.Trim();
                    if (recorded.Length == 0 || current.Contains(NormalizeManifestPath(recorded)))
                    {
                        continue;
                    }

                    DeleteObsoleteGeneratedFile(outputPath, recorded);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable manifest only costs pruning for this run.
            }
        }

        try
        {
            Directory.CreateDirectory(outputPath);
            await File.WriteAllLinesAsync(manifestPath, current.Order(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the manifest only means the next run cannot prune.
        }
    }

    /// <summary>
    /// Manifest of the files the last generation wrote, relative to the generated folder.
    /// </summary>
    private const string GeneratedManifestFileName = ".codegen-manifest";

    /// <summary>
    /// Stores manifest entries with forward slashes so a manifest written on Windows still prunes on
    /// Unix, and vice versa, when a repository is shared between them.
    /// </summary>
    private static string NormalizeManifestPath(string path) => path.Replace('\\', '/');

    private static void DeleteObsoleteGeneratedFile(string outputPath, string recordedRelativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(outputPath, recordedRelativePath));

        // A manifest is written by Aspire, but it is a file on disk in the user's repository, so a
        // hand-edited or corrupted entry must not be able to reach outside the generated folder.
        var root = Path.GetFullPath(outputPath);
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
        {
            return;
        }

        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that cannot be deleted is left alone; that is the pre-existing behaviour.
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static void SaveGenerationHash(string generatedPath, List<IntegrationReference> integrations)
    {
        var hashPath = Path.Combine(generatedPath, ".codegen-hash");
        var hash = ComputeIntegrationsHash(integrations);
        File.WriteAllText(hashPath, hash);
    }

    /// <summary>
    /// Computes a hash of the integration list for caching purposes.
    /// If any project references are present, includes a timestamp to force regeneration
    /// since project outputs can change between builds.
    /// </summary>
    private static string ComputeIntegrationsHash(List<IntegrationReference> integrations)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var integration in integrations.OrderBy(p => p.Name))
        {
            sb.Append(integration.Name);
            sb.Append(':');
            sb.Append(integration.Version ?? integration.Path ?? "");
            sb.Append(';');
        }

        // Project references are mutable — always regenerate when they're present
        if (integrations.Any(i => i.Source == IntegrationSource.Project))
        {
            sb.Append("timestamp:");
            sb.Append(DateTime.UtcNow.Ticks);
        }

        var bytes = System.IO.Hashing.XxHash3.Hash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    // ═══════════════════════════════════════════════════════════════
    // RUNTIME MANAGEMENT
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Ensures the GuestRuntime is created.
    /// </summary>
    private async Task EnsureRuntimeCreatedAsync(
        DirectoryInfo directory,
        IAppHostRpcClient rpcClient,
        CancellationToken cancellationToken)
    {
        if (_guestRuntime is null)
        {
            var runtimeSpec = await rpcClient.GetRuntimeSpecAsync(_resolvedLanguage.LanguageId, cancellationToken);
            CommandSpec[]? installDependencies = null;
            if (TypeScriptAppHostToolchainResolver.IsTypeScriptLanguage(_resolvedLanguage))
            {
                var toolchain = TypeScriptAppHostToolchainResolver.Resolve(directory, _environment, _logger);
                runtimeSpec = TypeScriptAppHostToolchainResolver.ApplyToRuntimeSpec(runtimeSpec, toolchain, directory);
            }
            else if (JavaAppHostToolchainResolver.IsJavaLanguage(_resolvedLanguage))
            {
                var resolution = JavaAppHostToolchainResolver.Resolve(directory, _logger);
                await JavaAppHostToolchainResolver.EnsureToolchainFilesExistAsync(resolution, cancellationToken);
                runtimeSpec = JavaAppHostToolchainResolver.ApplyToRuntimeSpec(
                    runtimeSpec,
                    resolution,
                    directory,
                    out installDependencies);
                _javaToolchainResolution = resolution;
            }

            _guestRuntime = new GuestRuntime(
                runtimeSpec,
                _logger,
                _environment,
                _profilingTelemetry,
                _childProcessFactory,
                _fileLoggerProvider,
                installDependencies);

            _logger.LogDebug("Created GuestRuntime for {RuntimeDisplayName}: Execute={Command} {Args}",
                runtimeSpec.DisplayName,
                runtimeSpec.Execute.Command,
                string.Join(" ", runtimeSpec.Execute.Args));
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // GUEST RUNTIME HELPERS
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Installs dependencies for the guest AppHost using GuestRuntime.
    /// </summary>
    private async Task<int> InstallDependenciesAsync(
        DirectoryInfo directory,
        IAppHostRpcClient rpcClient,
        IDictionary<string, string> environmentVariables,
        bool updateDependencies,
        bool treatMissingJavaScriptToolAsWarning,
        bool showProgress,
        bool reportEmptyFailureError,
        CancellationToken cancellationToken,
        bool forceCleanInstall = false)
    {
        await EnsureRuntimeCreatedAsync(directory, rpcClient, cancellationToken);

        if (_guestRuntime is null)
        {
            _interactionService.DisplayError("GuestRuntime not initialized. This is a bug.");
            return CliExitCodes.FailedToBuildArtifacts;
        }

        var statusDisplay = showProgress ? _interactionService : null;
        var (initResult, initOutput) = await _guestRuntime.InitializeAsync(directory, statusDisplay, cancellationToken);
        if (initResult != 0)
        {
            var lines = initOutput.GetLines().ToArray();
            if (lines.Length > 0)
            {
                _interactionService.DisplayLines(lines);
            }
            else if (reportEmptyFailureError)
            {
                _interactionService.DisplayError($"Failed to initialize {_resolvedLanguage?.DisplayName ?? "guest"} environment.");
            }
            return initResult;
        }

        if (_javaToolchainResolution is { } javaToolchain)
        {
            // Immediately before staging, so the AppHost can never be left with a cleared classpath.
            JavaAppHostToolchainResolver.ClearStagedDependencies(javaToolchain);
        }

        var (result, output) = await _guestRuntime.InstallDependenciesAsync(
            directory,
            environmentVariables,
            statusDisplay,
            cancellationToken,
            updateDependencies,
            forceCleanInstall);
        if (result != 0)
        {
            var lines = output.GetLines().ToArray();
            if (lines.Length > 0)
            {
                _interactionService.DisplayLines(lines);
            }
            else if (reportEmptyFailureError)
            {
                _interactionService.DisplayError($"Failed to install {_resolvedLanguage?.DisplayName ?? "guest"} dependencies.");
            }

            if (treatMissingJavaScriptToolAsWarning && MissingJavaScriptToolWarning.IsMatch(lines))
            {
                _interactionService.DisplayWarning(MissingJavaScriptToolWarning.GetMessage(directory, _resolvedLanguage, _environment));
                return 0;
            }
        }

        return result;
    }

    /// <summary>
    /// Executes the guest AppHost using GuestRuntime.
    /// </summary>
    private async Task<(int ExitCode, OutputCollector? Output)> ExecuteGuestAppHostAsync(
        FileInfo appHostFile,
        DirectoryInfo directory,
        IDictionary<string, string> environmentVariables,
        bool watchMode,
        bool noBuild,
        IAppHostRpcClient rpcClient,
        IGuestProcessLauncher launcher,
        Func<Task>? afterAppHostLaunchedAsync,
        GuestLaunchOptions? appHostLaunchOptions,
        CancellationToken cancellationToken)
    {
        await EnsureRuntimeCreatedAsync(directory, rpcClient, cancellationToken);

        if (_guestRuntime is null)
        {
            _interactionService.DisplayError("GuestRuntime not initialized. This is a bug.");
            return (CliExitCodes.FailedToDotnetRunAppHost, new OutputCollector());
        }

        return await _guestRuntime.RunAsync(appHostFile, directory, environmentVariables, watchMode, launcher, cancellationToken, noBuild: noBuild, afterAppHostLaunchedAsync: afterAppHostLaunchedAsync, appHostLaunchOptions: appHostLaunchOptions, statusDisplay: _interactionService);
    }

    /// <summary>
    /// Executes the guest AppHost for publishing using GuestRuntime.
    /// </summary>
    private async Task<(int ExitCode, OutputCollector? Output)> ExecuteGuestAppHostForPublishAsync(
        FileInfo appHostFile,
        DirectoryInfo directory,
        IDictionary<string, string> environmentVariables,
        string[]? publishArgs,
        bool noBuild,
        IAppHostRpcClient rpcClient,
        Action<OutputCollector> outputCollectorCreated,
        Func<Task>? afterAppHostLaunchedAsync,
        CancellationToken cancellationToken)
    {
        await EnsureRuntimeCreatedAsync(directory, rpcClient, cancellationToken);

        if (_guestRuntime is null)
        {
            _interactionService.DisplayError("GuestRuntime not initialized. This is a bug.");
            return (CliExitCodes.FailedToDotnetRunAppHost, new OutputCollector());
        }

        return await _guestRuntime.PublishAsync(
            appHostFile,
            directory,
            environmentVariables,
            publishArgs,
            _guestRuntime.CreateDefaultLauncher(outputCollectorCreated),
            noBuild: noBuild,
            afterAppHostLaunchedAsync: afterAppHostLaunchedAsync,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Computes a deterministic synthetic UserSecretsId from the AppHost file path.
    /// </summary>
    public Task<string?> GetUserSecretsIdAsync(FileInfo appHostFile, bool autoInit, CancellationToken cancellationToken)
    {
        var id = UserSecretsPathHelper.ComputeSyntheticUserSecretsId(appHostFile.FullName);
        return Task.FromResult<string?>(id);
    }

    /// <summary>
    /// Configures a language runtime's certificate bundle to trust the ASP.NET Core development certificate.
    /// </summary>
    internal async Task ConfigureCertificateBundleEnvironmentAsync(
        IDictionary<string, string> environmentVariables,
        DirectoryInfo workingDirectory,
        string? devCertPemPath,
        string environmentVariableName,
        string cacheFilePrefix,
        CancellationToken cancellationToken)
    {
        if (devCertPemPath is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(environmentVariableName))
        {
            throw new InvalidOperationException("The certificate bundle environment variable name cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(cacheFilePrefix) ||
            cacheFilePrefix.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new InvalidOperationException("The certificate bundle cache file prefix contains invalid characters.");
        }

        // Explicit AppHost configuration takes precedence over the inherited environment.
        // Environment variable names are case-insensitive on Windows.
        var configuredKeys = _environment.IsWindows()
            ? environmentVariables.Keys
                .Where(key => string.Equals(key, environmentVariableName, StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : environmentVariables.ContainsKey(environmentVariableName)
                ? [environmentVariableName]
                : [];
        var existingCertificateBundle = configuredKeys.LastOrDefault() is { } configuredKey
            ? environmentVariables[configuredKey]
            : _environment.GetEnvironmentVariable(environmentVariableName);
        var certificateBundlePath = devCertPemPath;

        if (!string.IsNullOrWhiteSpace(existingCertificateBundle))
        {
            try
            {
                var existingBundlePath = Path.GetFullPath(existingCertificateBundle, workingDirectory.FullName);
                var pathComparison = _environment.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (!string.Equals(existingBundlePath, devCertPemPath, pathComparison))
                {
                    var devCertificateContents = await File.ReadAllBytesAsync(devCertPemPath, cancellationToken);
                    var existingBundleContents = await File.ReadAllBytesAsync(existingBundlePath, cancellationToken);

                    // Place the Aspire certificate first because OpenSSL may select the first matching self-signed certificate.
                    byte[] bundleContents = [.. devCertificateContents, (byte)'\n', .. existingBundleContents];

                    // Cache by the final contents so unchanged inputs reuse the same immutable bundle.
                    var bundleHash = Convert.ToHexString(XxHash128.Hash(bundleContents)).ToLowerInvariant();
                    var bundleDirectory = Path.Combine(
                        _executionContext.AspireHomeDirectory.FullName,
                        DevCertificateCacheDirectoryName,
                        CertificateBundleCacheDirectoryName);
                    var bundlePath = Path.Combine(bundleDirectory, $"{cacheFilePrefix}-{bundleHash}.pem");

                    if (!File.Exists(bundlePath))
                    {
                        CertificateCacheWriter.WriteFile(bundlePath, bundleContents, _logger);
                    }

                    certificateBundlePath = bundlePath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _logger.LogWarning(ex, "Failed to combine {EnvironmentVariableName} bundle {ExistingBundlePath} with the Aspire development certificate", environmentVariableName, existingCertificateBundle);
                _interactionService.DisplayWarning(
                    $"Unable to add the Aspire development certificate to {environmentVariableName} '{existingCertificateBundle}'. The existing certificate bundle will be used unchanged.");
                certificateBundlePath = existingCertificateBundle;
            }
        }

        SetCertificateBundleEnvironmentVariable(environmentVariables, configuredKeys, environmentVariableName, certificateBundlePath);
    }

    private static void SetCertificateBundleEnvironmentVariable(
        IDictionary<string, string> environmentVariables,
        IEnumerable<string> configuredKeys,
        string environmentVariableName,
        string value)
    {
        foreach (var configuredKey in configuredKeys)
        {
            if (!string.Equals(configuredKey, environmentVariableName, StringComparison.Ordinal))
            {
                environmentVariables.Remove(configuredKey);
            }
        }

        environmentVariables[environmentVariableName] = value;
    }

}
