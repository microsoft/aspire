// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// What the commands of an <see cref="AppHostWorkspace"/> have downloaded or installed so far.
/// </summary>
/// <param name="Packages">The package folders of the workspace's NuGet global packages folder, as <c>&lt;id&gt;/&lt;version&gt;</c>.</param>
/// <param name="ToolFiles">
/// The files of the <c>dotnet</c> tool stores, relative to the workspace: global tools and the local tool cache in the
/// workspace's <c>dotnet</c> home, and local tool manifests (<c>dotnet-tools.json</c>) anywhere in the workspace.
/// </param>
/// <param name="AspireHomeFiles">The files in the workspace's Aspire home, relative to it.</param>
/// <param name="RestoreOutput">The content of the AppHost's <c>project.assets.json</c>, or <see langword="null"/> before restore.</param>
internal sealed record AcquisitionState(
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> ToolFiles,
    IReadOnlyList<string> AspireHomeFiles,
    string? RestoreOutput)
{
    /// <summary>
    /// Records the current state of <paramref name="workspace"/>, with <paramref name="assetsFilePath"/> as the restore output.
    /// </summary>
    public static AcquisitionState Capture(AppHostWorkspace workspace, string assetsFilePath)
    {
        // NuGet extracts each package into <global packages folder>/<lowercase id>/<lowercase version>/.
        var packages = Directory.EnumerateDirectories(workspace.NuGetPackagesDirectory)
            .SelectMany(static id => Directory.EnumerateDirectories(id).Select(version => $"{Path.GetFileName(id)}/{Path.GetFileName(version)}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        // `dotnet tool install --global` writes shims and the .store folder under <dotnet home>/.dotnet/tools/, and restoring
        // or running local tools writes <dotnet home>/.dotnet/toolResolverCache/ and needs a dotnet-tools.json manifest.
        var dotnetDirectory = Path.Combine(workspace.DotnetCliHomeDirectory, ".dotnet");
        var toolFiles = ListFiles(workspace.Root, Path.Combine(dotnetDirectory, "tools"))
            .Concat(ListFiles(workspace.Root, Path.Combine(dotnetDirectory, "toolResolverCache")))
            .Concat(Directory.EnumerateFiles(workspace.Root, "dotnet-tools.json", SearchOption.AllDirectories)
                .Where(file => !file.StartsWith(workspace.NuGetPackagesDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .Select(file => ToRelativePath(workspace.Root, file)))
            .Order(StringComparer.Ordinal)
            .ToList();

        return new AcquisitionState(
            packages,
            toolFiles,
            [.. ListFiles(workspace.AspireHomeDirectory, workspace.AspireHomeDirectory).Order(StringComparer.Ordinal)],
            File.Exists(assetsFilePath) ? File.ReadAllText(assetsFilePath) : null);
    }

    /// <summary>
    /// Describes the state for the scenario log, without the restore output.
    /// </summary>
    public string Describe() =>
        $"""
        NuGet packages ({Packages.Count}):
          {string.Join($"{Environment.NewLine}  ", Packages)}
        Tool store files ({ToolFiles.Count}):
          {string.Join($"{Environment.NewLine}  ", ToolFiles)}
        Aspire home files ({AspireHomeFiles.Count}):
          {string.Join($"{Environment.NewLine}  ", AspireHomeFiles)}
        Restore output: {(RestoreOutput is null ? "none" : $"{RestoreOutput.Length} characters")}

        """;

    private static IEnumerable<string> ListFiles(string relativeTo, string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Select(file => ToRelativePath(relativeTo, file))
            : [];

    private static string ToRelativePath(string relativeTo, string path) =>
        Path.GetRelativePath(relativeTo, path).Replace(Path.DirectorySeparatorChar, '/');
}
