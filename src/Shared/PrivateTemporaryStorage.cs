// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Configuration;

namespace Aspire.Shared;

/// <summary>
/// Allocates private temporary storage in a leased session under the configured Aspire home.
/// </summary>
internal sealed class PrivateTemporaryStorage : ITemporaryStorage, IDisposable
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly Lazy<(string Path, FileLock Lease)> _session;
    private bool _disposed;

    public PrivateTemporaryStorage(string home, IConfiguration configuration)
    {
        _session = new(() => CreateSession(home, configuration));
    }

    public string GetTempPath()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _session.Value.Path + Path.DirectorySeparatorChar;
    }

    public string GetTempFileName()
    {
        var path = Path.Combine(GetTempPath(), Path.GetRandomFileName());
        using var stream = CreateFile(path);
        return path;
    }

    public DirectoryInfo CreateTempSubdirectory(string? prefix = null)
    {
        prefix ??= "aspire-";
        if (prefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            prefix.Contains(Path.DirectorySeparatorChar) || prefix.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Temporary prefixes must not contain directory components.", nameof(prefix));
        }

        return CreatePrivateDirectory(Path.Combine(GetTempPath(), prefix + Path.GetRandomFileName()));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_session.IsValueCreated)
        {
            // Release the lease, but leave session contents for explicit cleanup in a later layer.
            _session.Value.Lease.Dispose();
        }
    }

    private static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    private static (string Path, FileLock Lease) CreateSession(string home, IConfiguration configuration)
    {
        var root = GetRoot(home);
        var session = Path.Combine(root, Path.GetRandomFileName());
        var lease = FileLock.AcquirePrivate(session + ".lock");
        try
        {
            CreatePrivateDirectory(session);
            if (configuration.GetBool("ASPIRE_PRESERVE_TEMP_FILES", defaultValue: false))
            {
                using var marker = CreateFile(Path.Combine(session, ".preserve"));
            }

            return (session, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static string GetRoot(string home)
    {
        if (!Path.IsPathFullyQualified(home) || !Directory.Exists(Path.GetDirectoryName(home)))
        {
            throw new IOException("Aspire temporary storage requires an existing absolute user home directory.");
        }

        ValidateRoot(home, isHome: true);
        var root = Path.Combine(home, "tmp");
        ValidateRoot(root, isHome: false);
        return root;
    }

    internal static CleanupResult DeleteAbandonedSessions(
        string home, Action<Exception, string> reportFailure, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = GetRoot(home);
        var deleted = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Sessions use Path.GetRandomFileName(): "abcdefgh.ijk". Their sibling
            // .lock disappears on normal shutdown, so it cannot identify abandoned sessions.
            var name = Path.GetFileName(directory);
            if (name.Length != 12 || name[8] != '.' ||
                name.Where((_, index) => index != 8).Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character)))
            {
                continue;
            }

            try
            {
                var info = new DirectoryInfo(directory);
                if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    Path.Exists(Path.Combine(directory, ".preserve")))
                {
                    skipped++;
                    continue;
                }

                var lockPath = directory + ".lock";
                var lockInfo = new FileInfo(lockPath);
                if (lockInfo.LinkTarget is not null || Directory.Exists(lockPath) ||
                    (lockInfo.Exists && (lockInfo.Attributes & FileAttributes.ReparsePoint) != 0))
                {
                    throw new IOException($"Invalid temporary session lease at '{lockPath}'.");
                }

                FileLock lease;
                try
                {
                    lease = FileLock.AcquirePrivate(lockPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The same non-waiting lease protocol used by allocation protects live
                    // sessions. Conservatively retain any session whose lease is unavailable.
                    // Windows reports access denied while a releasing owner's DeleteOnClose
                    // lease is pending deletion, so treat that as unavailable too.
                    skipped++;
                    continue;
                }

                using (lease)
                {
                    // Recheck under the lease in case another cleanup completed, or the
                    // session requested preservation, between enumeration and acquisition.
                    info.Refresh();
                    if (!info.Exists || info.LinkTarget is not null ||
                        (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        Path.Exists(Path.Combine(directory, ".preserve")))
                    {
                        skipped++;
                        continue;
                    }

                    Directory.Delete(directory, recursive: true);
                    deleted++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed++;
                reportFailure(exception, directory);
            }
        }

        return new CleanupResult(deleted, skipped, failed);
    }

    internal readonly record struct CleanupResult(int Deleted, int Skipped, int Failed);

    private static DirectoryInfo CreatePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Directory.CreateDirectory(path, DirectoryMode);
        }

        return CreateWindowsDirectory(path);
    }

    private static void ValidateRoot(string path, bool isHome)
    {
        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget is not null || (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new IOException($"Aspire temporary storage must not traverse a link at '{path}'.");
        }

        // The CLI can create its home before allocating temporary storage, using the user's umask
        // or inherited ACLs. Only tmp and its descendants require private permissions.
        if (isHome)
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            CreatePrivateDirectory(path);
        }
        directory.Refresh();
        if (directory.LinkTarget is not null)
        {
            throw new IOException($"Aspire temporary storage must not traverse a link at '{path}'.");
        }

        if (!isHome && !OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if (mode != DirectoryMode)
            {
                throw new IOException($"Unsupported permissions on Aspire temporary storage '{path}'. Set its permissions to 0700.");
            }

            // Only the owner (or a privileged administrator) can reapply this mode.
            File.SetUnixFileMode(path, mode);
        }
    }

    [SupportedOSPlatform("windows")]
    private static DirectoryInfo CreateWindowsDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Cannot determine the current Windows user.");
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var directory = new DirectoryInfo(path);
        directory.Create(security);
        var existing = directory.GetAccessControl();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = existing.GetOwner(typeof(SecurityIdentifier));
        // Elevated processes can create Administrators-owned directories. This is the same
        // privileged group already allowed in the DACL, not another ordinary user's ownership.
        // https://learn.microsoft.com/windows/win32/secauthz/owner-of-a-new-object
        if ((!user.Equals(owner) && !administrators.Equals(owner)) ||
            existing.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference) &&
                !system.Equals(rule.IdentityReference) && !administrators.Equals(rule.IdentityReference)))
        {
            throw new IOException($"Unsupported ownership or permissions on Aspire temporary storage '{path}'.");
        }

        return directory;
    }
}
