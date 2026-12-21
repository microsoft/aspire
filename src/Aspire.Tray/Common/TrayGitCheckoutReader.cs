// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Aspire.Tray;

/// <summary>Reads Git repository and worktree metadata from the filesystem.</summary>
internal static partial class TrayGitCheckoutReader
{
    public static TrayGitCheckout? Read(string appHostPath)
    {
        try
        {
            appHostPath = Path.GetFullPath(appHostPath);
            if (!System.IO.Directory.Exists(Path.GetDirectoryName(appHostPath)))
            {
                // A removed checkout must not inherit Git metadata from an unrelated ancestor.
                return null;
            }
            for (var root = Path.GetDirectoryName(appHostPath); root is not null; root = Path.GetDirectoryName(root))
            {
                var git = Path.Combine(root, ".git");
                string? realRoot = null;
                if (File.Exists(git))
                {
                    // Resolve links first: Git resolves a relative pointer from the real directory,
                    // while Path.GetFullPath would cancel ".." against a link's own name.
                    realRoot = ResolveLinks(root);
                    if (ReadPointer(git, realRoot) is not { } target)
                    {
                        return null;
                    }
                    git = target;
                    // A copied checkout retains its old .git pointer, so the Git directory must
                    // name this checkout in return. Git writes these paths with symbolic links
                    // resolved, while an AppHost can be reported through a link (/tmp and /var on
                    // macOS, or a linked workspace folder), so compare the real paths.
                    if (File.Exists(Path.Combine(git, "commondir")))
                    {
                        // A linked worktree: its administrative gitdir file points back to this
                        // checkout's .git, not the original's.
                        var backPointer = Path.Combine(git, "gitdir");
                        if (!File.Exists(backPointer)
                            || !TrayAppHostPath.Comparer.Equals(ResolveLinks(Path.GetFullPath(ReadMetadata(backPointer), git)),
                                Path.Combine(realRoot, ".git")))
                        {
                            return null;
                        }
                    }
                    else
                    {
                        // A primary checkout whose repository lives elsewhere, as created by
                        // "git init --separate-git-dir" or for a submodule. It has no commondir or
                        // gitdir file, and nothing in the repository need point back at it: a
                        // submodule's config names its checkout in core.worktree (relative to the
                        // Git directory when not absolute), but --separate-git-dir writes no such
                        // setting and Git takes the pointer's own directory as the checkout.
                        // https://git-scm.com/docs/git-config#Documentation/git-config.txt-coreworktree
                        var configFile = Path.Combine(git, "config");
                        if (!File.Exists(configFile))
                        {
                            return null;
                        }
                        var (worktree, bare) = ReadCoreSettings(configFile);
                        // Without core.worktree only the repository's shape can tell a real
                        // pointer from a copied or forged one: a bare repository has no primary
                        // checkout, and a directory named .git is the repository of the checkout
                        // that contains it, never of this one.
                        if (worktree is null
                            ? bare || Path.GetFileName(git).Equals(".git", StringComparison.OrdinalIgnoreCase)
                            : !TrayAppHostPath.Comparer.Equals(ResolveLinks(Path.GetFullPath(worktree, git)), realRoot))
                        {
                            return null;
                        }
                    }
                }
                else if (!System.IO.Directory.Exists(git))
                {
                    continue;
                }

                // commondir usually contains "../..". HEAD belongs to the individual checkout.
                // https://git-scm.com/docs/gitrepository-layout
                var commonFile = Path.Combine(git, "commondir");
                var common = File.Exists(commonFile) ? Path.GetFullPath(ReadMetadata(commonFile), git) : git;
                if (!System.IO.Directory.Exists(common) || !File.Exists(Path.Combine(common, "HEAD")))
                {
                    return null;
                }
                var headFile = Path.Combine(git, "HEAD");
                if (!File.Exists(headFile))
                {
                    return null;
                }
                var head = ReadMetadata(headFile);
                const string BranchPrefix = "ref: refs/heads/";
                // A repository using the reftable format keeps its branch in binary tables and
                // leaves this placeholder in HEAD for tools that expect the file:
                //   ref: refs/heads/.invalid
                // It is not a branch, so name the checkout after its directory, like a detached HEAD.
                // https://git-scm.com/docs/reftable
                const string ReftablePlaceholder = BranchPrefix + ".invalid";
                var label = head.StartsWith(BranchPrefix, StringComparison.Ordinal) && head != ReftablePlaceholder
                    ? head[BranchPrefix.Length..] : Path.GetFileName(root);
                if (string.IsNullOrWhiteSpace(label))
                {
                    label = Path.GetFileName(root);
                }
                if (string.IsNullOrWhiteSpace(label))
                {
                    // A checkout mounted as a drive root (subst X: C:\src\cart) has no name of its
                    // own, so name it after the directory behind the drive.
                    label = Path.GetFileName(Path.TrimEndingDirectorySeparator(ResolveLinks(root)));
                }
                var relative = GetRelativeAppHostPath(root, realRoot ?? ResolveLinks(root), appHostPath);
                // The real path identifies the repository, however each checkout was reached.
                common = Path.TrimEndingDirectorySeparator(ResolveLinks(common));
                // Match the platform's path comparison without making branch labels case-insensitive.
                var key = OperatingSystem.IsWindows()
                    ? new TrayApplicationKey(common.ToUpperInvariant(), relative.ToUpperInvariant())
                    : new TrayApplicationKey(common, relative);
                // The repository's directory names the application. The common layouts are:
                //   Shop/.git    an ordinary repository, inside its main checkout
                //   Shop/.bare   a bare clone beside its worktrees, with "gitdir: ./.bare" in Shop/.git
                //   Shop.git     a bare repository with no main checkout. Use a synthetic "Shop"
                //                root, so neither the suffix nor the parent directory names the app.
                // Anything else keeps its own name: the parent of a submodule's .git/modules/shared,
                // or of one of several repositories in a folder, says nothing about the application.
                // https://git-scm.com/docs/git-worktree
                var commonName = Path.GetFileName(common);
                var repository = Path.GetDirectoryName(common) is { } parent && IsContainedRepository(parent, common, commonName)
                    ? parent : common;
                var canonicalRoot = repository == common && commonName.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                    ? common[..^".git".Length] : repository;
                return new(key, root, label.ReplaceLineEndings(" ").Replace('\t', ' '), Path.Combine(canonicalRoot, relative), repository, relative);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // Missing or unreadable Git metadata must never hide an AppHost or guess a group.
        }
        return null;
    }

    /// <summary>Returns whether a repository belongs to the directory it is in, which then names it.</summary>
    private static bool IsContainedRepository(string parent, string common, string commonName)
    {
        // ".bare" is only ever a hidden clone's name, so accept it without the optional pointer.
        if (commonName.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || commonName.Equals(".bare", StringComparison.OrdinalIgnoreCase)
            || commonName.Equals(".bare.git", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            var git = Path.Combine(parent, ".git");
            return File.Exists(git) && ReadPointer(git, parent) is { } target
                && TrayAppHostPath.Comparer.Equals(Path.TrimEndingDirectorySeparator(target), common);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // This only chooses a name, so an unreadable neighbour must not cost the checkout its group.
            return false;
        }
    }

    /// <summary>
    /// Returns the real path of the Git directory a <c>.git</c> file points to, or null when the
    /// file is not a pointer.
    /// </summary>
    private static string? ReadPointer(string gitFile, string realRoot)
    {
        // Linked worktrees use "gitdir: /repo/.git/worktrees/cart"; relative paths
        // are relative to the pointer file, not the tray's working directory.
        const string Prefix = "gitdir:";
        var pointer = ReadMetadata(gitFile);
        return pointer.StartsWith(Prefix, StringComparison.Ordinal)
            ? ResolveLinks(Path.GetFullPath(pointer[Prefix.Length..].Trim(), realRoot)) : null;
    }

    /// <summary>
    /// Returns the AppHost's path inside its checkout, spelled the same way however the AppHost
    /// was reported, because the result identifies the application across checkouts.
    /// </summary>
    private static string GetRelativeAppHostPath(string root, string realRoot, string appHostPath)
    {
        // The reported path can spell a directory inside the checkout differently from a related
        // checkout: on Windows an extended-length path keeps 8.3 short names, such as
        //   \\?\C:\src\cart\LONGAP~1\apphost.cs   for   C:\src\cart\LongApplicationDirectory\apphost.cs
        // so compare real paths. The directory exists (Read checks it); the file may not.
        var directory = ResolveLinks(Path.GetDirectoryName(appHostPath)!);
        var file = ResolveLinks(appHostPath);
        // A file that is itself a link resolves to its target, which names another file, possibly
        // in this same directory. Only take the resolved name when it is still this entry's own.
        var name = new FileInfo(appHostPath).LinkTarget is null
            && TrayAppHostPath.Comparer.Equals(Path.GetDirectoryName(file), directory)
            ? Path.GetFileName(file) : Path.GetFileName(appHostPath);
        var relative = Path.GetRelativePath(realRoot, Path.Combine(directory, name));
        // A directory linked to somewhere outside the checkout has no real path inside it. Keep
        // the reported spelling then, which is at least stable for that checkout.
        return Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? Path.GetRelativePath(root, appHostPath) : relative;
    }

    /// <summary>
    /// Returns the Git directory's <c>core.worktree</c> setting, or null when it is not set, and
    /// whether <c>core.bare</c> marks the repository as having no checkout of its own.
    /// </summary>
    private static (string? Worktree, bool Bare) ReadCoreSettings(string configFile)
    {
        // The config file is line-based, with a section header before its variables:
        //   [core]
        //       bare = false
        //       worktree = "C:/src/shop repo"   # quotes and a trailing comment are optional
        //   [remote "origin"]
        // Section and variable names are case-insensitive. A value may quote parts of itself and
        // escapes \\ and \" (Git for Windows writes forward slashes, but accepts either). A
        // boolean is true as "true", "yes", "on" or "1", or when the name stands alone.
        // https://git-scm.com/docs/git-config#_syntax
        using var stream = OpenMetadata(configFile);
        using var reader = new StreamReader(stream);
        string? worktree = null;
        var bare = false;
        var inCore = false;
        // A config file is usually a few hundred bytes. The limit only bounds the work spent on
        // a file that is not one.
        for (var read = 0; reader.ReadLine() is { } line; read += line.Length + 1)
        {
            if (read > 1024 * 1024)
            {
                throw new IOException("Git configuration exceeds 1 MiB.");
            }
            line = line.Trim();
            if (line.StartsWith('['))
            {
                // A header can be followed by a comment or by the section's first variable:
                //   [core] # settings
                //   [core] bare = true
                var close = line.IndexOf(']');
                inCore = close > 0 && line[1..close].Trim().Equals("core", StringComparison.OrdinalIgnoreCase);
                line = close < 0 ? "" : line[(close + 1)..].TrimStart();
            }
            if (!inCore || line.Length == 0 || line[0] is '#' or ';')
            {
                continue;
            }
            // The name ends at whitespace, "=" or a comment; "bare # note" is a name standing alone.
            var end = line.IndexOfAny([' ', '\t', '=', '#', ';']);
            var name = end < 0 ? line : line[..end];
            var rest = end < 0 ? "" : line[end..].TrimStart();
            var value = new System.Text.StringBuilder();
            // Whitespace around a value is not part of it unless quoted, so remember how much of
            // the value is known to belong: "/src/shop " keeps its trailing space.
            var length = 0;
            var quoted = false;
            for (var i = 1; i < rest.Length && rest[0] == '='; i++)
            {
                var character = rest[i];
                if (character == '\\' && i + 1 < rest.Length)
                {
                    value.Append(rest[++i]);
                    length = value.Length;
                }
                else if (character == '"')
                {
                    quoted = !quoted;
                    length = value.Length;
                }
                else if (!quoted && character is '#' or ';')
                {
                    break;
                }
                else if (quoted || !char.IsWhiteSpace(character))
                {
                    value.Append(character);
                    length = value.Length;
                }
                else if (value.Length > 0)
                {
                    value.Append(character);
                }
            }
            // The last assignment wins, as it does for Git.
            var setting = rest.StartsWith('=') ? value.ToString(0, length) : "true";
            if (name.Equals("worktree", StringComparison.OrdinalIgnoreCase))
            {
                worktree = setting;
            }
            else if (name.Equals("bare", StringComparison.OrdinalIgnoreCase))
            {
                bare = setting.ToLowerInvariant() is "true" or "yes" or "on" or "1";
            }
        }
        return (string.IsNullOrEmpty(worktree) ? null : worktree, bare);
    }

    /// <summary>
    /// Returns the real path, with symbolic links and junctions resolved in every existing segment.
    /// <see cref="Path.GetFullPath(string)"/> does not follow links, and
    /// <see cref="FileSystemInfo.ResolveLinkTarget"/> only follows one in the last segment. On
    /// Windows the result is also free of substituted drives and of 8.3 short names, including in
    /// extended-length paths, which <see cref="Path.GetFullPath(string)"/> leaves as they are.
    /// </summary>
    private static string ResolveLinks(string path)
    {
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && GetWindowsFinalPath(path) is { } final)
        {
            return final;
        }
        // A link's target can itself lie under a link. Start over from the target, with a bound
        // so a cycle of links ends instead of looping.
        for (var followed = 0; followed < 32; followed++)
        {
            var root = Path.GetPathRoot(path) ?? "";
            var resolved = root;
            string? restart = null;
            var segments = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length; i++)
            {
                resolved = Path.Combine(resolved, segments[i]);
                // Every segment but the last is a directory, so one query usually answers both
                // whether it exists and whether it is a link.
                FileSystemInfo info = new DirectoryInfo(resolved);
                if (!info.Exists)
                {
                    info = new FileInfo(resolved);
                    if (!info.Exists)
                    {
                        // Nothing below a missing segment can be a link.
                        return Path.Combine([resolved, .. segments[(i + 1)..]]);
                    }
                }
                // Symbolic links carry this attribute on every platform, as do Windows junctions.
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    restart = Path.Combine([target.FullName, .. segments[(i + 1)..]]);
                    break;
                }
            }
            if (restart is null)
            {
                return resolved;
            }
            path = Path.GetFullPath(restart);
        }
        throw new IOException("Too many levels of symbolic links.");
    }

    /// <summary>
    /// Asks Windows for the path it opens, or returns null when the path cannot be opened (a
    /// missing segment, for example), in which case the caller walks the segments instead.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static unsafe string? GetWindowsFinalPath(string path)
    {
        // No access rights are requested, so this works on a directory whose contents the user may
        // not read, and FILE_FLAG_BACKUP_SEMANTICS is what lets CreateFile open a directory at all.
        // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-createfilew
        const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000;
        // CreateFile rejects a path of MAX_PATH (260) characters or more unless it is in the
        // extended-length form, whatever the process's long path setting. Without the prefix a
        // checkout near that limit would resolve here while its longer ".git" path fell back to
        // the segment walk, and the two results would no longer be comparable.
        // https://learn.microsoft.com/windows/win32/fileio/maximum-file-path-limitation
        var extended = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
        using var handle = CreateFile(extended, 0, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            return null;
        }
        // Flags 0 are FILE_NAME_NORMALIZED | VOLUME_NAME_DOS: long names, on a drive letter. The
        // result is the length without the terminator when it fits, and the size needed otherwise.
        // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew
        var buffer = new char[512];
        var length = Query();
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = Query();
        }
        if (length == 0 || length > buffer.Length)
        {
            return null;
        }

        uint Query()
        {
            fixed (char* pointer = buffer)
            {
                return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            }
        }
        // The path comes back in the extended-length form:
        //   \\?\C:\src\shop\.git
        //   \\?\UNC\server\share\shop\.git
        // Anything else, such as a volume without a drive letter, is only valid with its prefix.
        var final = new string(buffer, 0, (int)length);
        const string UncPrefix = @"\\?\UNC\";
        const string Prefix = @"\\?\";
        return final.StartsWith(UncPrefix, StringComparison.Ordinal) ? @"\\" + final[UncPrefix.Length..]
            : final.StartsWith(Prefix, StringComparison.Ordinal) && final.Length > Prefix.Length + 1 && final[Prefix.Length + 1] == ':'
                ? final[Prefix.Length..]
            : final;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags);

    private static string ReadMetadata(string path)
    {
        // Git replaces refs by renaming a lock file over them. Presentation reads must
        // permit that replacement, including on Windows, rather than blocking git switch.
        using var stream = OpenMetadata(path);
        using var reader = new StreamReader(stream);
        var buffer = new char[4097];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        return length <= 4096 ? new string(buffer, 0, length).Trim() : throw new IOException("Git metadata exceeds 4096 characters.");
    }

    internal static FileStream OpenMetadata(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
