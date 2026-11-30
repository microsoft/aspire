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

    // restoreProgressTargetsPath is the file from RestoreProgressTargets.GetOrCreateTargetsFile that reports
    // when restore starts and finishes, or null to detect the phases from build output alone.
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

        // Restoring NuGet packages and compiling can each take several seconds on a first run, so
        // follow the build output and report which one is running. The combined status is shown
        // until the output identifies a phase.
        if (restoreProgressTargetsPath is not null)
        {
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
                    var trimmed = line.AsSpan().Trim();
                    var isMarker = trimmed.SequenceEqual(RestoreProgressTargets.RestoreStartingMarker) ||
                        trimmed.SequenceEqual(RestoreProgressTargets.RestoreCompletedMarker);

                    // Phases only move forward. Several lines can identify the same phase, and repeating
                    // a status would restart its elapsed time.
                    var linePhase = GetBuildOutputPhase(trimmed);
                    if (linePhase > phase)
                    {
                        phase = linePhase;
                        updateStatus(linePhase is BuildOutputPhase.Restoring
                            ? InteractionServiceStrings.RestoringAppHostPackages
                            : InteractionServiceStrings.BuildingAppHost);
                    }

                    // The markers only exist for the CLI, so keep them out of logs and build error output.
                    if (!isMarker)
                    {
                        existingStandardOutputCallback?.Invoke(line);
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
    // When nothing needs restoring, NuGet prints "All projects are up-to-date for restore." instead of
    // the "Restored" lines.
    //
    // The ASPIRE_CLI_* markers come from RestoreProgressTargets and are the reliable signals: they don't
    // depend on the output language, and the completed marker is written once after every project is
    // restored. NuGet restores projects in parallel and prints a "Restored" line as each one finishes,
    // so those lines can't mark the end of restore.
    //
    // The markers are missing when the targets file isn't injected or a project overrides
    // CustomBeforeMicrosoftCommonTargets. Restore is then detected from NuGet's English messages, and
    // the build is detected from the first "<project> -> <output path>" line, which MSBuild doesn't
    // localize. Compiling prints nothing until a project finishes, so in that case the restore status
    // stays up until the first project is built.
    private static BuildOutputPhase GetBuildOutputPhase(ReadOnlySpan<char> trimmed)
    {
        if (trimmed.SequenceEqual(RestoreProgressTargets.RestoreStartingMarker) ||
            trimmed.SequenceEqual("Determining projects to restore..."))
        {
            return BuildOutputPhase.Restoring;
        }

        if (trimmed.SequenceEqual(RestoreProgressTargets.RestoreCompletedMarker) ||
            trimmed.SequenceEqual("All projects are up-to-date for restore.") ||
            IsBuildOutputPathLine(trimmed))
        {
            return BuildOutputPhase.Building;
        }

        return BuildOutputPhase.Unknown;
    }

    // Matches the line MSBuild prints when a project is built, such as
    // "MyApp.AppHost -> C:\src\MyApp.AppHost\bin\Debug\net10.0\MyApp.AppHost.dll". MSBuild always prints
    // the full output path after the separator. Requiring a rooted path excludes diagnostics that
    // contain " -> ", such as the dependency chains NuGet prints on their own lines under a NU1605 warning:
    //
    //     C:\src\MyApp\MyApp.csproj : warning NU1605: Detected package downgrade: Foo from 2.0.0 to 1.0.0. ...
    //      MyApp -> Bar 1.0.0 -> Foo (>= 2.0.0)
    //      MyApp -> Foo (>= 1.0.0)
    private static bool IsBuildOutputPathLine(ReadOnlySpan<char> trimmed)
    {
        const string separator = " -> ";
        var separatorIndex = trimmed.IndexOf(separator, StringComparison.Ordinal);
        return separatorIndex > 0 && Path.IsPathRooted(trimmed[(separatorIndex + separator.Length)..]);
    }

    private enum BuildOutputPhase
    {
        Unknown,
        Restoring,
        Building
    }
}
