// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Utils;

/// <summary>
/// Provides an MSBuild targets file that reports when NuGet restore starts and finishes during
/// <c>dotnet build</c>, so the CLI can tell restore from compile without parsing localized output.
/// </summary>
/// <remarks>
/// The file is injected through the <c>CustomBeforeMicrosoftCommonTargets</c> property, which
/// Microsoft.Common.CurrentVersion.targets imports into every project. Environment variables become
/// MSBuild properties, so setting it on the build process environment reaches every project in the
/// build without changing project files. A project that sets the property itself takes precedence,
/// in which case the markers are never written and the CLI shows a single status for the whole build.
/// See https://learn.microsoft.com/visualstudio/msbuild/customize-your-build#customize-all-net-builds.
/// </remarks>
internal static class RestoreProgressTargets
{
    internal const string CustomBeforeMicrosoftCommonTargetsName = "CustomBeforeMicrosoftCommonTargets";
    internal const string RestoreStartingMarker = "ASPIRE_CLI_RESTORE_STARTING";
    internal const string RestoreCompletedMarker = "ASPIRE_CLI_RESTORE_COMPLETED";

    // The restore phase of "dotnet build" runs the Restore target once on the entry project, and that
    // target restores every project in the graph. AfterTargets="Restore" therefore fires once, after
    // the last project is restored, unlike NuGet's per-project "Restored <project>" lines.
    //
    // Setting CustomBeforeMicrosoftCommonTargets replaces MSBuild's default value, so the default
    // Custom.Before.Microsoft.Common.targets extension point is still imported when it exists.
    internal const string Content =
        $$"""
        <Project>
          <Import Project="$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.Before.Microsoft.Common.targets" Condition="Exists('$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.Before.Microsoft.Common.targets')" />
          <Target Name="_AspireCliReportRestoreStarting" BeforeTargets="Restore">
            <Message Importance="high" Text="{{RestoreStartingMarker}}" />
          </Target>
          <Target Name="_AspireCliReportRestoreCompleted" AfterTargets="Restore">
            <Message Importance="high" Text="{{RestoreCompletedMarker}}" />
          </Target>
        </Project>
        """;

    // An imported file that is newer than a project's outputs makes MSBuild recompile it, because MSBuild
    // adds the most recently modified import to $(MSBuildAllProjects), an input to CoreCompile. The file
    // is written fresh for each build, so it's backdated to keep it from ever being the newest import.
    internal static DateTime LastWriteTimeUtc { get; } = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Writes the targets file to temporary storage.
    /// </summary>
    /// <returns>The targets file, which is deleted when disposed, or <see langword="null"/> if it couldn't be created.</returns>
    internal static RestoreProgressTargetsFile? CreateTargetsFile(ITemporaryStorage temporaryStorage, ILogger logger)
    {
        string? path = null;
        try
        {
            path = temporaryStorage.GetTempFileName();
            File.WriteAllText(path, Content);
            File.SetLastWriteTimeUtc(path, LastWriteTimeUtc);
            return new RestoreProgressTargetsFile(path, logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to create the restore progress targets file {Path}.", path);
            if (path is not null)
            {
                RestoreProgressTargetsFile.TryDelete(path, logger);
            }

            return null;
        }
    }
}

/// <summary>
/// A restore progress targets file in temporary storage that is deleted when disposed.
/// </summary>
internal sealed class RestoreProgressTargetsFile(string path, ILogger logger) : IDisposable
{
    public string Path { get; } = path;

    public void Dispose() => TryDelete(Path, logger);

    internal static void TryDelete(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to delete the restore progress targets file {Path}.", path);
        }
    }
}