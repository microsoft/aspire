// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Hashing;
using System.Text;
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
/// in which case the markers are never written and the CLI falls back to parsing build output.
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

    /// <summary>
    /// Gets the path to the targets file, creating it in the CLI cache directory if needed.
    /// </summary>
    /// <returns>The targets file path, or <see langword="null"/> if the file couldn't be created.</returns>
    internal static string? GetOrCreateTargetsFile(DirectoryInfo cacheDirectory, ILogger logger)
    {
        // The file must keep a stable path and timestamp between builds. MSBuild adds the most recently
        // modified import to $(MSBuildAllProjects), which is an input to CoreCompile, so writing a fresh
        // file for each build would recompile every project on every run. Naming the file after its
        // content lets CLI versions with different content coexist without rewriting each other's file.
        var hash = Convert.ToHexString(XxHash3.Hash(Encoding.UTF8.GetBytes(Content))).ToLowerInvariant();
        var directory = Path.Combine(cacheDirectory.FullName, "msbuild");
        var path = Path.Combine(directory, $"restore-progress-{hash}.targets");

        if (File.Exists(path))
        {
            return path;
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(directory);

            // Concurrent CLI processes can create the file at the same time. Write to a unique file and
            // move it into place so a build never imports a partially written file.
            tempPath = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, Content);

            try
            {
                File.Move(tempPath, path, overwrite: false);
                tempPath = null;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process created the file first. Its content is identical.
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to create the restore progress targets file {Path}.", path);
            return null;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Failed to delete temporary file {Path}.", tempPath);
                }
            }
        }
    }
}
