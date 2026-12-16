// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Semver;

namespace Aspire.Cli.Utils;

internal static class AppHostHelper
{
    internal static async Task<(bool IsCompatibleAppHost, string? AspireHostingVersion)> CheckAppHostCompatibilityAsync(IDotNetCliRunner runner, IInteractionService interactionService, FileInfo projectFile, AspireCliTelemetry telemetry, DirectoryInfo workingDirectory, string logFilePath, CancellationToken cancellationToken)
    {
        var appHostInformation = await GetAppHostInformationAsync(runner, interactionService, projectFile, telemetry, workingDirectory, cancellationToken);

        return EvaluateAppHostCompatibility(
            appHostInformation.ExitCode,
            appHostInformation.IsAspireHost,
            appHostInformation.AspireHostingVersion,
            interactionService,
            logFilePath);
    }

    /// <summary>
    /// Applies the SemVer minimum-version gate (and user-facing error display) for an AppHost
    /// using already-fetched project information. Use this when the caller has cached the
    /// MSBuild result and wants to avoid issuing another <c>dotnet msbuild -getProperty</c>
    /// invocation to evaluate compatibility.
    /// </summary>
    internal static (bool IsCompatibleAppHost, string? AspireHostingVersion) EvaluateAppHostCompatibility(
        int exitCode,
        bool isAspireHost,
        string? aspireHostingVersion,
        IInteractionService interactionService,
        string logFilePath)
    {
        if (exitCode != 0)
        {
            interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, ErrorStrings.ProjectCouldNotBeAnalyzed, logFilePath));
            return (false, null);
        }

        if (!isAspireHost)
        {
            interactionService.DisplayError(ErrorStrings.ProjectIsNotAppHost);
            return (false, null);
        }

        if (!SemVersion.TryParse(aspireHostingVersion, out var aspireVersion))
        {
            interactionService.DisplayError(ErrorStrings.CouldNotParseAspireSDKVersion);
            return (false, null);
        }

        var minimumVersion = SemVersion.Parse("9.2.0");
        if (aspireVersion.ComparePrecedenceTo(minimumVersion) < 0)
        {
            interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, ErrorStrings.AspireSDKVersionNotSupported, aspireHostingVersion));
            return (false, aspireHostingVersion);
        }

        // NOTE: When we go to support < 9.2.0 app hosts this is where we'll make
        //       a determination as to whether the apphost supports backchannel or not.
        return (true, aspireHostingVersion);
    }

    internal static async Task<(int ExitCode, bool IsAspireHost, string? AspireHostingVersion)> GetAppHostInformationAsync(IDotNetCliRunner runner, IInteractionService interactionService, FileInfo projectFile, AspireCliTelemetry telemetry, DirectoryInfo workingDirectory, CancellationToken cancellationToken)
    {
        using var activity = telemetry.StartDiagnosticActivity(kind: ActivityKind.Client);

        var relativePath = Path.GetRelativePath(workingDirectory.FullName, projectFile.FullName);
        var appHostInformationResult = await interactionService.ShowStatusAsync(
            $"{InteractionServiceStrings.CheckingProjectType}: {relativePath}",
            () => runner.GetAppHostInformationAsync(
                projectFile,
                new ProcessInvocationOptions(),
                cancellationToken),
            emoji: KnownEmojis.Microscope);

        return appHostInformationResult;
    }

    // restoreProgressTargetsPath is the file from RestoreProgressTargets.CreateTargetsFile that reports
    // when restore starts and finishes, or null to show a single status for the whole build.
    internal static async Task<int> BuildAppHostAsync(IDotNetCliRunner runner, IInteractionService interactionService, FileInfo projectFile, bool noRestore, IDictionary<string, string>? env, string? restoreProgressTargetsPath, ProcessInvocationOptions options, bool showElapsedTime, CancellationToken cancellationToken)
    {
        // The status omits the AppHost path: it can be long enough to wrap the spinner, and the
        // run summary already shows which AppHost started.
        if (noRestore)
        {
            return await interactionService.ShowStatusAsync(
                InteractionServiceStrings.BuildingAppHost,
                () => runner.BuildAsync(projectFile, noRestore, env, options, cancellationToken),
                emoji: KnownEmojis.HammerAndWrench,
                showElapsedTime: showElapsedTime);
        }

        // Restoring NuGet packages and compiling can each take several seconds on a first run, so the
        // injected targets file reports when restore starts and finishes. The combined status is shown
        // until the first marker, and for the whole build when the markers never appear.
        if (restoreProgressTargetsPath is not null)
        {
            // MSBuild sees this environment value before evaluating project files. A repository that
            // sets this hook only when it is empty will skip its own targets. Users can opt out with
            // ASPIRE_CLI_DISABLE_RESTORE_PROGRESS=true to leave the hook unset.
            env = new Dictionary<string, string>(env ?? new Dictionary<string, string>())
            {
                [RestoreProgressTargets.CustomBeforeMicrosoftCommonTargetsName] = restoreProgressTargetsPath
            };
        }

        return await interactionService.ShowDynamicStatusAsync(
            InteractionServiceStrings.RestoringAndBuildingAppHost,
            async updateStatus =>
            {
                var phase = BuildOutputPhase.Unknown;
                var existingStandardOutputCallback = options.StandardOutputCallback;
                options.StandardOutputCallback = line =>
                {
                    // Keep the internal progress markers out of the captured output shown when a build fails.
                    var linePhase = GetMarkerPhase(line.AsSpan().Trim());
                    if (linePhase is BuildOutputPhase.Unknown)
                    {
                        existingStandardOutputCallback?.Invoke(line);
                        return;
                    }

                    // Phases only move forward. Repeating a status would restart its elapsed time.
                    if (linePhase > phase)
                    {
                        phase = linePhase;
                        updateStatus(linePhase is BuildOutputPhase.Restoring
                            ? InteractionServiceStrings.RestoringAppHostPackages
                            : InteractionServiceStrings.BuildingAppHost);
                    }
                };

                try
                {
                    return await runner.BuildAsync(projectFile, noRestore, env, options, cancellationToken);
                }
                finally
                {
                    options.StandardOutputCallback = existingStandardOutputCallback;
                }
            },
            emoji: KnownEmojis.HammerAndWrench,
            showElapsedTime: showElapsedTime);
    }

    // The CLI runs dotnet build with MSBUILDTERMINALLOGGER=false, so the console logger prints restore
    // output before any compile output. For an AppHost that references another project:
    //
    //     ASPIRE_CLI_RESTORE_STARTING
    //     Determining projects to restore...
    //     Restored C:\src\MyApp.ApiService\MyApp.ApiService.csproj (in 5.59 sec).
    //     Restored C:\src\MyApp.AppHost\MyApp.AppHost.csproj (in 18.71 sec).
    //     ASPIRE_CLI_RESTORE_COMPLETED
    //     MyApp.ApiService -> C:\src\MyApp.ApiService\bin\Debug\net10.0\MyApp.ApiService.dll
    //     MyApp.AppHost -> C:\src\MyApp.AppHost\bin\Debug\net10.0\MyApp.AppHost.dll
    //
    // The ASPIRE_CLI_* markers come from RestoreProgressTargets. They don't depend on the output
    // language, and the completed marker is written once after every project is restored. NuGet's own
    // output can't mark the end of restore: it restores projects in parallel and prints a "Restored"
    // line as each one finishes.
    //
    // The markers are missing when the targets file isn't injected or a project overrides
    // CustomBeforeMicrosoftCommonTargets. The combined restore and build status then stays up for the
    // whole build.
    private static BuildOutputPhase GetMarkerPhase(ReadOnlySpan<char> trimmed)
    {
        if (trimmed.SequenceEqual(RestoreProgressTargets.RestoreStartingMarker))
        {
            return BuildOutputPhase.Restoring;
        }

        if (trimmed.SequenceEqual(RestoreProgressTargets.RestoreCompletedMarker))
        {
            return BuildOutputPhase.Building;
        }

        return BuildOutputPhase.Unknown;
    }

    private enum BuildOutputPhase
    {
        Unknown,
        Restoring,
        Building
    }
}
