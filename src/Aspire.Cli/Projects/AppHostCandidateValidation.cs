// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Projects;

/// <summary>
/// Classifies AppHost candidates that are deleted or replaced while discovery inspects them.
/// </summary>
/// <remarks>
/// Another process can remove a candidate at any point between enumeration and use. The failures
/// that follow vary by platform and by which step observed the removal: a missing file or directory,
/// a probe process that cannot start in its working directory (for example ENOENT/ENOTDIR on Unix or
/// ERROR_DIRECTORY on Windows), or an MSBuild probe that exits nonzero without throwing. Rather than
/// classifying each of those, these helpers check whether the candidate still resolves to a file.
/// </remarks>
internal static class AppHostCandidateValidation
{
    /// <summary>
    /// Validates an AppHost candidate, returning <see langword="null"/> when the candidate no longer exists.
    /// </summary>
    public static async Task<AppHostValidationResult?> ValidateExistingAppHostAsync(this IAppHostProject handler, FileInfo appHostFile, ILogger logger, CancellationToken cancellationToken)
    {
        AppHostValidationResult result;
        try
        {
            result = await handler.ValidateAppHostAsync(appHostFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsVanished(ex, appHostFile))
        {
            logger.LogDebug(ex, "AppHost candidate {AppHostFile} disappeared during validation.", appHostFile.FullName);
            return null;
        }

        // Validation can run an MSBuild probe for several seconds. A project deleted after the probe
        // starts makes MSBuild exit nonzero, which would otherwise look like a possibly unbuildable AppHost.
        if (!Exists(appHostFile))
        {
            logger.LogDebug("AppHost candidate {AppHostFile} disappeared during validation.", appHostFile.FullName);
            return null;
        }

        return result;
    }

    /// <summary>
    /// Evaluates a static AppHost check, treating a candidate that no longer exists as not an AppHost.
    /// </summary>
    public static bool IsExistingAppHost(FileInfo appHostFile, Func<FileInfo, bool> isAppHost)
    {
        try
        {
            // Static checks can fall back to name heuristics that still match after the file is gone.
            return isAppHost(appHostFile) && Exists(appHostFile);
        }
        catch (Exception ex) when (IsVanished(ex, appHostFile))
        {
            return false;
        }
    }

    /// <summary>
    /// Determines whether <paramref name="exception"/> was caused by <paramref name="appHostFile"/> disappearing.
    /// </summary>
    public static bool IsVanished(Exception exception, FileInfo appHostFile)
        => (exception is IOException or UnauthorizedAccessException or Win32Exception) && !Exists(appHostFile);

    /// <summary>
    /// Determines whether <paramref name="appHostFile"/> still resolves to an existing file.
    /// </summary>
    public static bool Exists(FileInfo appHostFile)
    {
        // FileInfo caches its state on first access, so query a fresh instance. FileInfo.Exists is
        // false for a directory that replaced the file, but it describes a symlink itself rather than its
        // target, so a link whose target was removed still needs to be resolved.
        var current = new FileInfo(appHostFile.FullName);
        if (!current.Exists)
        {
            return false;
        }

        if (current.LinkTarget is null)
        {
            return true;
        }

        try
        {
            return current.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true };
        }
        catch (IOException)
        {
            // A symlink cycle cannot resolve to a usable AppHost file.
            return false;
        }
    }
}
