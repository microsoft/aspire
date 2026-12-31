// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

/// <summary>
/// Publishes staged files without removing the destination first.
/// </summary>
internal static class FileReplacement
{
    /// <summary>
    /// Moves a staged file into place. Pass <see langword="null"/> for <paramref name="destinationExists"/>
    /// to check for an existing destination at publication time.
    /// </summary>
    internal static void MoveIntoPlace(string sourcePath, string destinationPath, bool overwrite, bool? destinationExists)
    {
        if (OperatingSystem.IsWindows() && overwrite && (destinationExists ?? File.Exists(destinationPath)))
        {
            // Replace preserves the destination ACL and works with readers that share deletion.
            // An overwrite move can fail on Windows even when the reader allows deletion.
            File.Replace(sourcePath, destinationPath, destinationBackupFileName: null);
        }
        else
        {
            File.Move(sourcePath, destinationPath, overwrite);
        }
    }
}
