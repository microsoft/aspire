// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests.Helpers;

internal sealed class TrayWorktreeRepository : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("aspire-tray-worktrees-");
    private readonly bool _bare;
    public string Root => _directory.FullName;

    /// <summary>
    /// Writes the pointers between a linked worktree and its Git directory as absolute paths,
    /// as <c>git worktree add</c> does, instead of relative ones.
    /// </summary>
    public bool AbsolutePointers { get; init; }

    /// <summary>The bare repository's path under <see cref="Root"/>.</summary>
    public string BareDirectory { get; init; } = "Shop.git";

    /// <summary>The main checkout's path under <see cref="Root"/>, for a repository that has one.</summary>
    public string MainCheckout { get; init; } = "main";

    public string CommonDirectory => _bare ? Path.Combine(_directory.FullName, BareDirectory) : Path.Combine(_directory.FullName, MainCheckout, ".git");

    public TrayWorktreeRepository(bool bare = false)
    {
        _bare = bare;
    }

    public string CreateHost(string checkout, string? branch, string relativePath = "Shop.AppHost/apphost.cs")
    {
        Directory.CreateDirectory(CommonDirectory);
        if (!File.Exists(Path.Combine(CommonDirectory, "HEAD")))
        {
            File.WriteAllText(Path.Combine(CommonDirectory, "HEAD"), "ref: refs/heads/main");
        }
        var root = Path.Combine(_directory.FullName, checkout);
        Directory.CreateDirectory(root);
        var linked = _bare || checkout != MainCheckout;
        var git = linked ? Path.Combine(CommonDirectory, "worktrees", Path.GetFileName(checkout)) : CommonDirectory;
        Directory.CreateDirectory(git);
        if (linked)
        {
            var checkoutGit = Path.Combine(root, ".git");
            File.WriteAllText(checkoutGit, "gitdir: " + (AbsolutePointers ? git : Path.GetRelativePath(root, git)));
            File.WriteAllText(Path.Combine(git, "commondir"), "../..");
            File.WriteAllText(Path.Combine(git, "gitdir"), AbsolutePointers ? checkoutGit : Path.GetRelativePath(git, checkoutGit));
        }
        File.WriteAllText(Path.Combine(git, "HEAD"), branch is null ? new string('a', 40) : "ref: refs/heads/" + branch);
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
