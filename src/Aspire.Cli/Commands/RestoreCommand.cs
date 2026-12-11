// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.Processes;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

/// <summary>
/// Restores dependencies for .NET AppHost projects and generates SDK code for guest (non-.NET) AppHost projects.
/// For guest AppHosts, always regenerates without checking the hash, unlike <c>aspire run</c> which
/// skips code generation when the package hash is unchanged.
/// </summary>
internal sealed class RestoreCommand : BaseCommand
{
    internal override HelpGroup HelpGroup => HelpGroup.AppCommands;

    protected override bool UpdateNotificationsEnabled => true;

    private readonly IProjectLocator _projectLocator;
    private readonly IAppHostProjectFactory _projectFactory;
    private readonly ILanguageDiscovery _languageDiscovery;
    private readonly IDotNetCliRunner _runner;
    private readonly IDotNetSdkInstaller _sdkInstaller;
    private readonly IInteractionService _interactionService;
    private readonly IAuxiliaryBackchannelMonitor _backchannelMonitor;
    private readonly IAppHostStopper _appHostStopper;
    private readonly IEnvironment _environment;
    private readonly IProcessExecutionFactory _processExecutionFactory;
    private readonly ILogger<RestoreCommand> _logger;

    private static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);

    public RestoreCommand(
        IProjectLocator projectLocator,
        IAppHostProjectFactory projectFactory,
        ILanguageDiscovery languageDiscovery,
        IDotNetCliRunner runner,
        IDotNetSdkInstaller sdkInstaller,
        IInteractionService interactionService,
        IAuxiliaryBackchannelMonitor backchannelMonitor,
        IAppHostStopper appHostStopper,
        IEnvironment environment,
        IProcessExecutionFactory processExecutionFactory,
        ILogger<RestoreCommand> logger,
        CommonCommandServices services)
        : base("restore", RestoreCommandStrings.Description, services)
    {
        _projectLocator = projectLocator;
        _projectFactory = projectFactory;
        _languageDiscovery = languageDiscovery;
        _runner = runner;
        _sdkInstaller = sdkInstaller;
        _interactionService = interactionService;
        _backchannelMonitor = backchannelMonitor;
        _appHostStopper = appHostStopper;
        _environment = environment;
        _processExecutionFactory = processExecutionFactory;
        _logger = logger;

        Options.Add(s_appHostOption);
    }

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        var passedAppHostProjectFile = parseResult.GetValue(s_appHostOption);

        try
        {
            using var activity = Telemetry.StartDiagnosticActivity(Name);

            FileInfo? effectiveAppHostFile = null;
            GuestAppHostProject? configOnlyGuestProject = null;
            DirectoryInfo? configOnlyProjectDirectory = null;

            try
            {
                var searchResult = await _projectLocator.UseOrFindAppHostProjectFileAsync(
                    passedAppHostProjectFile,
                    MultipleAppHostProjectsFoundBehavior.Prompt,
                    createSettingsFile: false,
                    cancellationToken);

                effectiveAppHostFile = searchResult.SelectedProjectFile;
            }
            catch (ProjectLocatorException ex) when (ex.IsAppHostNotFound)
            {
                (configOnlyGuestProject, configOnlyProjectDirectory) = TryResolveConfigOnlyGuestProject(passedAppHostProjectFile);

                if (configOnlyGuestProject is null || configOnlyProjectDirectory is null)
                {
                    throw;
                }
            }

            if (configOnlyGuestProject is not null && configOnlyProjectDirectory is not null)
            {
                _logger.LogDebug(
                    "Restoring SDK code for config-only guest AppHost in {Directory}",
                    configOnlyProjectDirectory.FullName);

                if (!await StopRunningGuestAppHostsAsync(configOnlyProjectDirectory, appHostFile: null, configOnlyGuestProject.LanguageId, cancellationToken))
                {
                    return CommandResult.Failure(
                        CliExitCodes.FailedToBuildArtifacts,
                        string.Format(CultureInfo.CurrentCulture, StopCommandStrings.FailedToStopAppHost, configOnlyProjectDirectory.FullName));
                }

                var success = await _interactionService.ShowStatusAsync(
                    RestoreCommandStrings.RestoringSdkCode,
                    async () => await configOnlyGuestProject.BuildAndGenerateSdkAsync(configOnlyProjectDirectory, updateDependencies: false, cancellationToken: cancellationToken),
                    emoji: KnownEmojis.Gear);

                if (success)
                {
                    _interactionService.DisplaySuccess(
                        string.Format(CultureInfo.CurrentCulture, RestoreCommandStrings.RestoreSucceeded, AspireConfigFile.FileName));
                    return CommandResult.Success();
                }

                return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
            }

            if (effectiveAppHostFile is null)
            {
                return CommandResult.Failure(CliExitCodes.FailedToFindProject);
            }

            var project = _projectFactory.TryGetProject(effectiveAppHostFile);

            if (project is null)
            {
                return CommandResult.Failure(CliExitCodes.FailedToFindProject, RestoreCommandStrings.UnrecognizedAppHostType);
            }

            if (project is DotNetAppHostProject)
            {
                if (!await SdkInstallHelper.EnsureSdkInstalledAsync(_sdkInstaller, InteractionService, Telemetry, cancellationToken: cancellationToken))
                {
                    return CommandResult.Failure(CliExitCodes.SdkNotInstalled);
                }

                var appHostDirectory = effectiveAppHostFile.Directory!;
                _logger.LogDebug("Restoring packages for {AppHost} in {Directory}", effectiveAppHostFile.FullName, appHostDirectory.FullName);

                var restoreExitCode = await _interactionService.ShowStatusAsync(
                    RestoreCommandStrings.RestoringSdkCode,
                    async () => await _runner.RestoreAsync(effectiveAppHostFile, new ProcessInvocationOptions(), cancellationToken),
                    emoji: KnownEmojis.Gear);

                if (restoreExitCode == 0)
                {
                    _interactionService.DisplaySuccess(
                        string.Format(CultureInfo.CurrentCulture, RestoreCommandStrings.RestoreSucceeded, effectiveAppHostFile.Name));
                    return CommandResult.Success();
                }

                return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
            }

            if (project is GuestAppHostProject guestProject)
            {
                var directory = effectiveAppHostFile.Directory!;
                _logger.LogDebug("Restoring SDK code for {AppHost} in {Directory}", effectiveAppHostFile.FullName, directory.FullName);

                if (!await StopRunningGuestAppHostsAsync(directory, effectiveAppHostFile, guestProject.LanguageId, cancellationToken))
                {
                    return CommandResult.Failure(
                        CliExitCodes.FailedToBuildArtifacts,
                        string.Format(CultureInfo.CurrentCulture, StopCommandStrings.FailedToStopAppHost, effectiveAppHostFile.Name));
                }

                var success = await _interactionService.ShowStatusAsync(
                    RestoreCommandStrings.RestoringSdkCode,
                    async () => await guestProject.BuildAndGenerateSdkAsync(effectiveAppHostFile, updateDependencies: false, cancellationToken: cancellationToken),
                    emoji: KnownEmojis.Gear);

                if (success)
                {
                    _interactionService.DisplaySuccess(
                        string.Format(CultureInfo.CurrentCulture, RestoreCommandStrings.RestoreSucceeded, effectiveAppHostFile.Name));
                    return CommandResult.Success();
                }

                return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
            }

            return CommandResult.Failure(CliExitCodes.FailedToFindProject, RestoreCommandStrings.UnrecognizedAppHostType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CommandResult.Cancelled();
        }
        catch (ProjectLocatorException ex)
        {
            return HandleProjectLocatorException(ex);
        }
        catch (NonInteractiveException)
        {
            return CommandResult.Failure(CliExitCodes.MissingRequiredArgument);
        }
        catch (BundleExtractionException ex)
        {
            Telemetry.RecordError(ex.Message, ex);
            return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts, ex.Message);
        }
        catch (Exception ex)
        {
            var errorMessage = string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.UnexpectedErrorOccurred, ex.Message);
            Telemetry.RecordError(errorMessage, ex);
            return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts, errorMessage);
        }
    }

    internal async Task<bool> StopRunningGuestAppHostsAsync(
        DirectoryInfo directory,
        FileInfo? appHostFile,
        string languageId,
        CancellationToken cancellationToken)
    {
        var canonicalDirectory = PathNormalizer.ResolveToFilesystemPath(directory.FullName);
        var canonicalAppHostPath = appHostFile is null
            ? null
            : PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName);

        var launcher = new ProcessGuestLauncher(languageId, _logger, fileLoggerProvider: null, _processExecutionFactory, outputCollectorCreated: null);
        var environmentVariables = new Dictionary<string, string>();
        DirectoryInfo? cleanInstallDirectory = null;
        if (languageId is KnownLanguageId.TypeScript or KnownLanguageId.TypeScriptAlias &&
            TypeScriptAppHostToolchainResolver.Resolve(directory, _environment, _logger) == TypeScriptAppHostToolchain.Npm)
        {
            var (installDirectory, _, output) = await GuestRuntime.ResolveNpmInstallDirectoryAsync(
                directory, launcher, environmentVariables, cancellationToken);
            if (installDirectory is not null)
            {
                if (GuestRuntime.HasNpmLockfile(installDirectory))
                {
                    cleanInstallDirectory = new DirectoryInfo(PathNormalizer.ResolveToFilesystemPath(installDirectory.FullName));
                }
            }
            else if (output is null || !MissingJavaScriptToolWarning.IsMatch(output.GetLines()))
            {
                if (output is not null)
                {
                    _interactionService.DisplayLines(output.GetLines());
                }

                return false;
            }
            // Without npm there is no clean install. Let SDK generation apply its existing
            // missing-tool policy based on whether npm integration hosts are needed.
        }

        // A clean npm restore can remove native executables still loaded by a running AppHost.
        await _backchannelMonitor.ScanAsync(
            cancellationToken,
            pruneOrphanedSockets: false,
            throwOnDiscoveryFailure: true,
            requireIdentifiedLiveAppHosts: cleanInstallDirectory is not null).ConfigureAwait(false);

        foreach (var connection in _backchannelMonitor.Connections.ToArray())
        {
            if (connection.AppHostInfo?.AppHostPath is not { Length: > 0 } appHostPath)
            {
                continue;
            }

            var canonicalRunningPath = PathNormalizer.ResolveToFilesystemPath(appHostPath);
            var matchesAppHost = canonicalAppHostPath is not null
                ? StringComparers.FileSystemPath.Equals(canonicalRunningPath, canonicalAppHostPath)
                : Path.GetDirectoryName(canonicalRunningPath) is { } runningDirectory &&
                    StringComparers.FileSystemPath.Equals(runningDirectory, canonicalDirectory);

            if (!matchesAppHost && cleanInstallDirectory is not null)
            {
                var runningAppHost = new FileInfo(canonicalRunningPath);
                if (runningAppHost.Extension.ToLowerInvariant() is ".ts" or ".mts" or ".cts" or ".js" or ".mjs" or ".cjs" &&
                    ProjectLocator.IsUnderDirectory(runningAppHost, cleanInstallDirectory))
                {
                    var (runningInstallDirectory, _, output) = await GuestRuntime.ResolveNpmInstallDirectoryAsync(
                        runningAppHost.Directory!, launcher, environmentVariables, cancellationToken);
                    if (runningInstallDirectory is null)
                    {
                        if (output is not null)
                        {
                            _interactionService.DisplayLines(output.GetLines());
                        }

                        return false;
                    }

                    matchesAppHost = StringComparers.FileSystemPath.Equals(
                        PathNormalizer.ResolveToFilesystemPath(runningInstallDirectory.FullName), cleanInstallDirectory.FullName);
                }
            }

            if (!matchesAppHost)
            {
                continue;
            }

            var appHostInfo = connection.AppHostInfo;
            if (!await _appHostStopper.StopAppHostAsync(appHostInfo, connection.StopAppHostAsync, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("Failed to stop running guest AppHost {AppHostPath} before restoring dependencies", appHostPath);
                return false;
            }
        }

        return true;
    }

    private (GuestAppHostProject? Project, DirectoryInfo? Directory) TryResolveConfigOnlyGuestProject(FileInfo? passedAppHostProjectFile)
    {
        var searchDirectory = GetFallbackSearchDirectory(passedAppHostProjectFile);
        if (searchDirectory is null)
        {
            return (null, null);
        }

        while (searchDirectory is not null)
        {
            AspireConfigFile? config;
            try
            {
                config = AspireConfigFile.Load(searchDirectory.FullName);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "Ignoring invalid config while resolving config-only guest AppHost in {Directory}", searchDirectory.FullName);
                return (null, null);
            }

            if (config is not null)
            {
                if (!string.IsNullOrWhiteSpace(config.AppHost?.Path))
                {
                    return (null, null);
                }

                if (!string.IsNullOrWhiteSpace(config.AppHost?.Language))
                {
                    var language = _languageDiscovery.GetLanguageById(config.AppHost.Language);
                    if (language is null)
                    {
                        _logger.LogDebug("Configured AppHost language '{Language}' is not available for config-only restore in {Directory}", config.AppHost.Language, searchDirectory.FullName);
                        return (null, null);
                    }

                    if (_projectFactory.GetProject(language) is GuestAppHostProject guestProject)
                    {
                        _logger.LogInformation(
                            "Using config-only guest AppHost restore for language {Language} in {Directory}",
                            language.LanguageId.Value,
                            searchDirectory.FullName);
                        return (guestProject, searchDirectory);
                    }

                    return (null, null);
                }
            }

            searchDirectory = searchDirectory.Parent;
        }

        return (null, null);
    }

    private DirectoryInfo? GetFallbackSearchDirectory(FileInfo? passedAppHostProjectFile)
    {
        if (passedAppHostProjectFile is null)
        {
            return ExecutionContext.WorkingDirectory;
        }

        if (Directory.Exists(passedAppHostProjectFile.FullName))
        {
            return new DirectoryInfo(passedAppHostProjectFile.FullName);
        }

        return null;
    }
}
