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

    internal static async Task<int> BuildAppHostAsync(IDotNetCliRunner runner, IInteractionService interactionService, FileInfo projectFile, bool noRestore, IDictionary<string, string>? env, ProcessInvocationOptions options, bool showElapsedTime, CancellationToken cancellationToken)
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
        return await interactionService.ShowDynamicStatusAsync(
            InteractionServiceStrings.RestoringAndBuildingAppHost,
            async updateStatus =>
            {
                var phase = BuildOutputPhase.Unknown;
                var existingStandardOutputCallback = options.StandardOutputCallback;
                options.StandardOutputCallback = line =>
                {
                    // Phases only move forward. NuGet prints a result line for each restored project,
                    // and repeating the same status would restart its elapsed time.
                    var linePhase = GetBuildOutputPhase(line);
                    if (linePhase > phase)
                    {
                        phase = linePhase;
                        updateStatus(linePhase is BuildOutputPhase.Restoring
                            ? InteractionServiceStrings.RestoringAppHostPackages
                            : InteractionServiceStrings.BuildingAppHost);
                    }

                    existingStandardOutputCallback?.Invoke(line);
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

    // The CLI runs dotnet build with MSBUILDTERMINALLOGGER=false, so the console logger prints NuGet
    // restore progress before any compile output:
    //
    //     Determining projects to restore...
    //     Restored C:\src\MyApp.AppHost\MyApp.AppHost.csproj (in 4.76 sec).
    //     All projects are up-to-date for restore.
    //     MyApp.AppHost -> C:\src\MyApp.AppHost\bin\Debug\net10.0\MyApp.AppHost.dll
    //
    // "Determining projects to restore..." marks the start of restore. A "Restored <project>" or
    // "All projects are up-to-date for restore." line marks its end, after which MSBuild compiles.
    // Compiling prints nothing until each project finishes, so the end of restore is the only
    // signal that the build has started.
    //
    // NuGet localizes these messages, so they're only recognized when the .NET SDK writes English
    // output. In other languages, no phase is detected and the combined status stays for the whole
    // build.
    private static BuildOutputPhase GetBuildOutputPhase(string line)
    {
        var trimmed = line.AsSpan().Trim();

        if (trimmed.SequenceEqual("Determining projects to restore..."))
        {
            return BuildOutputPhase.Restoring;
        }

        if (trimmed.StartsWith("Restored ", StringComparison.Ordinal) ||
            trimmed.SequenceEqual("All projects are up-to-date for restore."))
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
