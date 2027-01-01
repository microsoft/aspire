// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray;

/// <summary>An application across checkouts, independent of branch names and process lifetimes.</summary>
internal readonly record struct TrayApplicationKey(string GitDirectory, string AppHostPath);

/// <summary>Immutable repository and checkout metadata, independent of tray interaction state.</summary>
/// <param name="Application">The application this checkout shares with related worktrees.</param>
/// <param name="Directory">The root of this checkout.</param>
/// <param name="Label">The branch, or the checkout's directory name when it has none.</param>
/// <param name="CanonicalAppHostPath">Names the application the same way from every checkout. The path need not exist.</param>
/// <param name="RepositoryDirectory">Where the repository is: the directory that contains it, or the repository itself when it stands alone. Tells clones apart.</param>
/// <param name="RelativeAppHostPath">The AppHost's path inside any checkout. Tells the AppHosts of one repository apart.</param>
internal sealed record TrayGitCheckout(TrayApplicationKey Application, string Directory, string Label, string CanonicalAppHostPath,
    string RepositoryDirectory, string RelativeAppHostPath);
