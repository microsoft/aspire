// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Aspire.Shared.Recording;

/// <summary>
/// Creates directories that only the current user can access, on every platform.
/// </summary>
/// <remarks>
/// <see cref="DirectoryHelper.CreateWithOwnerOnlyPermissions"/> only restricts access on Unix: on Windows the directory
/// inherits its parent's ACL. That suits directories under the user's profile, but recordings can be elsewhere: a
/// recording goes wherever the user points it, and the state directory, which holds each recorder's control key, is
/// under <c>ASPIRE_HOME</c>. Either can be in a shared folder such as <c>C:\Users\Public</c>.
/// </remarks>
internal static class OwnerOnlyDirectory
{
    /// <summary>
    /// Creates a directory only the current user can access, or restricts an existing one to the current user.
    /// </summary>
    /// <remarks>
    /// Files created in the directory inherit its access, and moving the directory keeps it.
    /// </remarks>
    public static void Create(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            CreateOnWindows(path);
        }
        else
        {
            DirectoryHelper.CreateWithOwnerOnlyPermissions(path);
        }
    }

    // A protected DACL (no inherited entries) that grants only the current user full control, inherited by the
    // directory's files and subdirectories. A new directory gets it as it is created, so there's no moment where the
    // parent's ACL applies. An existing one is restricted, as the Unix path repairs an existing directory's mode. It is
    // the same rule as Aspire's private temporary storage (src/Shared/PrivateTemporaryStorage.cs).
    [SupportedOSPlatform("windows")]
    private static void CreateOnWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Cannot determine the current Windows user.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        var directory = new DirectoryInfo(path);
        if (directory.Exists)
        {
            directory.SetAccessControl(security);
        }
        else
        {
            directory.Create(security);
        }
    }
}
