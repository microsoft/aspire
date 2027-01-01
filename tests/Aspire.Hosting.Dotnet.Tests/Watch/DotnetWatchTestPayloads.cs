// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

/// <summary>
/// Writes fake .NET watch payloads with the shape that Aspire.Hosting.Dotnet ships: one watcher folder per SDK major under
/// <c>dotnet-watch/</c>, and the watch host and project evaluation adapter under <c>dotnet-watch-host/</c>.
/// </summary>
internal static class DotnetWatchTestPayloads
{
    public const string RuntimeAssetFileName = "Microsoft.CodeAnalysis.dll";

    /// <summary>
    /// Writes the watcher folders <c>&lt;toolsDirectory&gt;/10/</c> and <c>&lt;toolsDirectory&gt;/11/</c> and the watch
    /// host folder, as the build lays them out for GA watchers.
    /// </summary>
    public static void CreateLayout(string toolsDirectory, string watchHostDirectory)
    {
        CreateWatcher(Path.Combine(toolsDirectory, "10"), runtimeVersion: "10.0.16", versionsRuntimeVersion: "10.0.0");
        CreateWatcher(Path.Combine(toolsDirectory, "11"), runtimeVersion: "11.0.1", versionsRuntimeVersion: "11.0.0");
        CreateWatchHost(watchHostDirectory);
    }

    /// <summary>
    /// Writes a watcher into <paramref name="directory"/>: its assembly, a runtime asset, a <c>deps.json</c> that also
    /// lists a satellite assembly that is left out (as in the shipped payloads), its runtimeconfig, the hot reload agents,
    /// and, when <paramref name="versionsRuntimeVersion"/> is set, the Aspire versions runtimeconfig. The runtime asset is
    /// next to the assembly, or at <paramref name="runtimeAssetLocalPath"/>, which the <c>deps.json</c> then records as
    /// its <c>localPath</c>. Returns the assembly path.
    /// </summary>
    public static string CreateWatcher(string directory, string runtimeVersion, string? versionsRuntimeVersion, string? runtimeAssetLocalPath = null)
    {
        Directory.CreateDirectory(directory);
        var toolPath = Path.Combine(directory, DotnetWatchPayload.ToolAssemblyFileName);
        File.WriteAllText(toolPath, string.Empty);
        var runtimeAssetPath = Path.Combine(directory, (runtimeAssetLocalPath ?? RuntimeAssetFileName).Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(runtimeAssetPath)!);
        File.WriteAllText(runtimeAssetPath, string.Empty);
        WriteDepsJson(Path.ChangeExtension(toolPath, ".deps.json"), GetMajor(runtimeVersion), DotnetWatchPayload.ToolName, includeResources: true, runtimeAssetLocalPath);
        WriteRuntimeConfig(
            Path.ChangeExtension(toolPath, ".runtimeconfig.json"),
            ("Microsoft.NETCore.App", runtimeVersion),
            ("Microsoft.AspNetCore.App", runtimeVersion));

        if (versionsRuntimeVersion is not null)
        {
            WriteRuntimeConfig(
                Path.Combine(directory, DotnetWatchPayload.VersionsRuntimeConfigFileName),
                ("Microsoft.NETCore.App", versionsRuntimeVersion),
                ("Microsoft.AspNetCore.App", versionsRuntimeVersion));
        }

        foreach (var agent in DotnetWatchPayload.HotReloadAgentPaths)
        {
            var agentPath = Path.Combine(directory, agent);
            Directory.CreateDirectory(Path.GetDirectoryName(agentPath)!);
            File.WriteAllText(agentPath, string.Empty);
        }

        return toolPath;
    }

    /// <summary>
    /// Writes a watch host into <paramref name="directory"/>, with the runtimeconfig shape that the SDK writes for it, and
    /// the project evaluation adapter that ships next to it.
    /// </summary>
    public static void CreateWatchHost(string directory)
    {
        Directory.CreateDirectory(directory);
        var hostPath = Path.Combine(directory, DotnetWatchHostProtocol.AssemblyFileName);
        File.WriteAllText(hostPath, string.Empty);
        File.WriteAllText(Path.Combine(directory, RuntimeAssetFileName), string.Empty);
        File.WriteAllText(Path.Combine(directory, DotnetWatchProjectEvaluationProtocol.AssemblyFileName), string.Empty);
        File.WriteAllText(Path.Combine(directory, DotnetWatchProjectEvaluationProtocol.SdkQueryProjectFileName), "<Project />");
        WriteDepsJson(Path.ChangeExtension(hostPath, ".deps.json"), 10, Path.GetFileNameWithoutExtension(hostPath), includeResources: false, runtimeAssetLocalPath: null);
        File.WriteAllText(Path.ChangeExtension(hostPath, ".runtimeconfig.json"), """
            {
              "runtimeOptions": {
                "tfm": "net10.0",
                "rollForward": "Major",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "10.0.0"
                }
              }
            }
            """);
    }

    public static void WriteRuntimeConfig(string path, params (string Name, string Version)[] frameworks)
    {
        var content = new
        {
            runtimeOptions = new
            {
                tfm = $"net{GetMajor(frameworks[0].Version)}.0",
                frameworks = frameworks.Select(static f => new { name = f.Name, version = f.Version }).ToArray(),
                configProperties = new Dictionary<string, object> { ["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = false },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true }));
    }

    // The shape of a framework-dependent application's deps.json: the application's own library and one package library
    // whose runtime asset sits next to the application, or at the localPath that SDK 11 writes for package assets.
    private static void WriteDepsJson(string path, int major, string applicationName, bool includeResources, string? runtimeAssetLocalPath)
    {
        var target = $".NETCoreApp,Version=v{major}.0";
        var package = new Dictionary<string, object>
        {
            ["runtime"] = new Dictionary<string, object>
            {
                [$"lib/net{major}.0/{RuntimeAssetFileName}"] = runtimeAssetLocalPath is null ? new { } : (object)new { localPath = runtimeAssetLocalPath },
            },
        };
        if (includeResources)
        {
            package["resources"] = new Dictionary<string, object>
            {
                [$"lib/net{major}.0/de/Microsoft.CodeAnalysis.resources.dll"] = new { locale = "de" },
            };
        }

        var content = new Dictionary<string, object>
        {
            ["runtimeTarget"] = new { name = target, signature = "" },
            ["targets"] = new Dictionary<string, object>
            {
                [target] = new Dictionary<string, object>
                {
                    [$"{applicationName}/1.0.0"] = new Dictionary<string, object>
                    {
                        ["dependencies"] = new Dictionary<string, string> { ["Microsoft.CodeAnalysis"] = "5.0.0" },
                        ["runtime"] = new Dictionary<string, object> { [$"{applicationName}.dll"] = new { } },
                    },
                    ["Microsoft.CodeAnalysis/5.0.0"] = package,
                },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static int GetMajor(string version) =>
        int.Parse(version.AsSpan(0, version.IndexOf('.')), CultureInfo.InvariantCulture);
}
