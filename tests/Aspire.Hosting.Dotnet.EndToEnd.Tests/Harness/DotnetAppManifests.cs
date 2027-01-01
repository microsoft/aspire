// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// Reads the dependency manifest (<c>*.deps.json</c>) and the runtime configuration (<c>*.runtimeconfig.json</c>) of a
/// framework-dependent .NET application.
/// </summary>
internal static class DotnetAppManifests
{
    // The .NET host accepts comments and trailing commas in both files.
    private static readonly JsonDocumentOptions s_documentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Returns the version of the library <paramref name="name"/> in the runtime target of a dependency manifest, or
    /// <see langword="null"/> when the manifest does not list it.
    /// </summary>
    public static string? GetLibraryVersion(string depsJson, string name)
    {
        foreach (var library in GetRuntimeTarget(depsJson).AsObject())
        {
            var separator = library.Key.IndexOf('/');
            if (separator > 0 && string.Equals(library.Key[..separator], name, StringComparison.OrdinalIgnoreCase))
            {
                return library.Key[(separator + 1)..];
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the files, relative to the application folder, that the runtime assets of a dependency manifest resolve to.
    /// </summary>
    /// <remarks>
    /// A framework-dependent application's manifest lists each library's assets in its runtime target:
    /// <code>
    /// {
    ///   "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0", "signature": "" },
    ///   "targets": {
    ///     ".NETCoreApp,Version=v10.0": {
    ///       "Microsoft.DotNet.HotReload.Watch.Aspire/10.0.405": { "runtime": { "Microsoft.DotNet.HotReload.Watch.Aspire.dll": {} } },
    ///       "Humanizer.Core/2.14.1": { "runtime": { "lib/net6.0/Humanizer.dll": { "assemblyVersion": "2.14.0.0" } } },
    ///       "System.IO.Hashing/10.0.16": { "runtime": { "lib/net10.0/System.IO.Hashing.dll": { "localPath": "System.IO.Hashing.dll" } } },
    ///       "Microsoft.CodeAnalysis.Common/5.9.0": { "resources": { "lib/net10.0/de/Microsoft.CodeAnalysis.resources.dll": { "locale": "de" } } }
    ///     }
    ///   }
    /// }
    /// </code>
    /// The host finds an application-local runtime asset at its <c>localPath</c> when the manifest has one, otherwise by
    /// file name next to the application. <c>_._</c> marks a library without assets. Resource (satellite) assets are left
    /// out: the host treats missing ones as informational
    /// (<see href="https://github.com/dotnet/runtime/blob/4c3c15ce09e962942f29778d5b36f55beb3b9f98/src/native/corehost/hostpolicy/deps_resolver.cpp#L366-L382"/>).
    /// </remarks>
    public static IReadOnlyList<string> GetRuntimeAssetFiles(string depsJson)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var library in GetRuntimeTarget(depsJson).AsObject())
        {
            if (library.Value?["runtime"] is not JsonObject runtimeAssets)
            {
                continue;
            }

            foreach (var asset in runtimeAssets)
            {
                var file = asset.Value?["localPath"]?.GetValue<string>() ?? asset.Key[(asset.Key.LastIndexOf('/') + 1)..];
                if (file != "_._")
                {
                    files.Add(file);
                }
            }
        }

        return [.. files];
    }

    /// <summary>
    /// Parses a runtime configuration.
    /// </summary>
    public static JsonObject ParseRuntimeConfig(string runtimeConfigJson) =>
        JsonNode.Parse(runtimeConfigJson, documentOptions: s_documentOptions)?.AsObject()
            ?? throw new InvalidDataException("The runtime configuration is empty.");

    /// <summary>
    /// Returns the shared frameworks that a runtime configuration references, in file order.
    /// </summary>
    /// <remarks>
    /// <c>runtimeOptions</c> references one framework with <c>framework</c> or several with <c>frameworks</c>:
    /// <code>
    /// { "runtimeOptions": { "tfm": "net10.0", "frameworks": [ { "name": "Microsoft.NETCore.App", "version": "10.0.16" } ] } }
    /// </code>
    /// </remarks>
    public static IReadOnlyList<(string Name, string Version)> GetFrameworks(JsonObject runtimeConfig)
    {
        var options = runtimeConfig["runtimeOptions"] ?? throw new InvalidDataException("The runtime configuration has no runtimeOptions.");
        IEnumerable<JsonNode?> frameworks = options["frameworks"] is JsonArray array ? array : [options["framework"]];
        return
        [
            .. frameworks.OfType<JsonNode>().Select(static framework => (
                framework["name"]?.GetValue<string>() ?? string.Empty,
                framework["version"]?.GetValue<string>() ?? string.Empty)),
        ];
    }

    private static JsonNode GetRuntimeTarget(string depsJson)
    {
        var manifest = JsonNode.Parse(depsJson, documentOptions: s_documentOptions)
            ?? throw new InvalidDataException("The dependency manifest is empty.");
        var targetName = manifest["runtimeTarget"]?["name"]?.GetValue<string>()
            ?? throw new InvalidDataException("The dependency manifest has no runtime target.");
        return manifest["targets"]?[targetName]
            ?? throw new InvalidDataException($"The dependency manifest has no '{targetName}' target.");
    }
}
