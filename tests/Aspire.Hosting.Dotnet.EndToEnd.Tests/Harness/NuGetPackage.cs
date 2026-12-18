// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// Read access to the files and the nuspec of a <c>.nupkg</c> file.
/// </summary>
internal sealed class NuGetPackage : IDisposable
{
    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _files;

    private NuGetPackage(string path, ZipArchive archive)
    {
        Path = path;
        _archive = archive;
        // A package is a zip file whose entry names are package-relative paths with '/' separators. NuGet writes no
        // directory entries, but other zip tools do (names ending with '/').
        _files = archive.Entries
            .Where(static entry => !entry.FullName.EndsWith('/'))
            .ToDictionary(static entry => entry.FullName, StringComparer.Ordinal);

        var metadata = ReadNuspecMetadata(archive, path);
        Id = GetRequiredValue(metadata, "id", path);
        Version = GetRequiredValue(metadata, "version", path);
        Dependencies = [.. ReadDependencies(metadata)];
    }

    /// <summary>
    /// Gets the path of the package file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Gets the package ID from the nuspec.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the package version from the nuspec.
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Gets the package-relative paths of the files in the package, for example
    /// <c>tools/dotnet-watch/10/Microsoft.DotNet.HotReload.Watch.Aspire.dll</c>.
    /// </summary>
    public IReadOnlyCollection<string> Files => _files.Keys;

    /// <summary>
    /// Gets the package dependencies of every target framework group.
    /// </summary>
    public IReadOnlyList<NuGetPackageDependency> Dependencies { get; }

    public static NuGetPackage Open(string path)
    {
        var archive = ZipFile.OpenRead(path);
        try
        {
            return new NuGetPackage(path, archive);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public bool Contains(string file) => _files.ContainsKey(file);

    public byte[] ReadAllBytes(string file)
    {
        using var stream = GetEntry(file).Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public string ReadAllText(string file)
    {
        // Detects a byte order mark, as the .NET host and MSBuild do for the JSON and XML files in a package.
        using var reader = new StreamReader(GetEntry(file).Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public void Dispose() => _archive.Dispose();

    private ZipArchiveEntry GetEntry(string file) =>
        _files.TryGetValue(file, out var entry)
            ? entry
            : throw new FileNotFoundException($"The package '{Path}' has no '{file}'.");

    // The nuspec is the one .nuspec file at the package root, for example:
    //   <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
    //     <metadata>
    //       <id>Aspire.Hosting.Dotnet</id>
    //       <version>17.1.0-dev</version>
    //       <dependencies>
    //         <group targetFramework="net10.0">
    //           <dependency id="Aspire.Hosting" version="17.1.0-dev" exclude="Build,Analyzers" />
    //         </group>
    //       </dependencies>
    //     </metadata>
    //   </package>
    // The namespace depends on the nuspec schema version, so elements are matched by local name. Older nuspecs list
    // dependencies directly under <dependencies>, without groups.
    private static XElement ReadNuspecMetadata(ZipArchive archive, string path)
    {
        var nuspecs = archive.Entries
            .Where(static entry => !entry.FullName.Contains('/') && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nuspecs.Count != 1)
        {
            throw new InvalidDataException($"The package '{path}' has {nuspecs.Count} nuspec files at its root instead of one.");
        }

        using var stream = nuspecs[0].Open();
        var document = XDocument.Load(stream);
        return Elements(document.Root, "metadata").SingleOrDefault()
            ?? throw new InvalidDataException($"The nuspec of '{path}' has no metadata element.");
    }

    private static IEnumerable<NuGetPackageDependency> ReadDependencies(XElement metadata)
    {
        foreach (var dependencies in Elements(metadata, "dependencies"))
        {
            foreach (var dependency in Elements(dependencies, "dependency"))
            {
                yield return CreateDependency(dependency, targetFramework: null);
            }

            foreach (var group in Elements(dependencies, "group"))
            {
                foreach (var dependency in Elements(group, "dependency"))
                {
                    yield return CreateDependency(dependency, (string?)group.Attribute("targetFramework"));
                }
            }
        }

        static NuGetPackageDependency CreateDependency(XElement dependency, string? targetFramework) =>
            new((string?)dependency.Attribute("id") ?? string.Empty, (string?)dependency.Attribute("version"), targetFramework);
    }

    private static string GetRequiredValue(XElement metadata, string name, string path) =>
        Elements(metadata, name).SingleOrDefault()?.Value.Trim() is { Length: > 0 } value
            ? value
            : throw new InvalidDataException($"The nuspec of '{path}' has no {name}.");

    private static IEnumerable<XElement> Elements(XElement? parent, string localName) =>
        parent?.Elements().Where(element => element.Name.LocalName == localName) ?? [];
}

/// <summary>
/// A dependency in a nuspec.
/// </summary>
/// <param name="Id">The ID of the package depended on.</param>
/// <param name="Version">The version range, as written in the nuspec.</param>
/// <param name="TargetFramework">The target framework of the dependency group, or <see langword="null"/> outside groups.</param>
internal sealed record NuGetPackageDependency(string Id, string? Version, string? TargetFramework);
