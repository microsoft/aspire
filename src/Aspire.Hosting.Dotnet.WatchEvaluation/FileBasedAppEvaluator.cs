// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Evaluates file-based apps (<c>dotnet run app.cs</c>) with the .NET CLI of the selected SDK:
/// <c>dotnet build app.cs --no-restore -getProperty:... -getItem:...</c>.
/// </summary>
/// <remarks>
/// <para>
/// The SDK creates a file-based app's project in memory from its directives, with types that are SDK internals and differ
/// between SDK bands and majors. The property and item queries of <c>dotnet build</c> evaluate a file-based app without
/// building it and worked on every SDK 10 and 11 band that was tried (10.0.2xx to 11.0.1xx); the SDK does not document
/// this use of them, or whether they leave files in the app's cache directory.
/// </para>
/// <para>
/// The CLI reports final values only, without the files and lines that assign them, so issues point at the app, and
/// targets cannot be read: neither customized run targets nor targets that add references or change their build context
/// can be detected. It reports no import list either, so a node lists the app's <c>.cs</c> file and the
/// <c>Directory.*</c> files that apply to it, but not the files that those import.
/// </para>
/// </remarks>
internal sealed partial class FileBasedAppEvaluator(DotnetWatchEvaluationInput input)
{
    // Output of a run for a few of these names:
    //   {
    //     "Properties": { "Configuration": "Debug", "MSBuildToolsPath": "/usr/local/share/dotnet/sdk/10.0.405", ... },
    //     "Items": {
    //       "ProjectReference": [ { "Identity": "Lib/Lib.csproj", "FullPath": "/src/app/Lib/Lib.csproj", "SetConfiguration": "", ... } ],
    //       "ProjectCapability": [ { "Identity": "AspNetCore", ... }, ... ]
    //     }
    //   }
    private static readonly string[] s_directoryFilePropertyNames = ["DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath"];
    private static readonly string[] s_referenceContextPropertyNames =
        ["_GlobalPropertiesToRemoveFromProjectReferences", "PassOutputPathToReferencedProjects", "ShouldUnsetParentConfigurationAndPlatform"];

    // Bounds what a run can make this process hold; a file-based app's output is far smaller.
    private const int MaxOutputChars = 4 * 1024 * 1024;

    private readonly string[] _propertyNames =
    [
        .. DotnetWatchProjectEvaluationProtocol.PropertyNames
            .Concat(s_directoryFilePropertyNames)
            .Concat(s_referenceContextPropertyNames)
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>
    /// Evaluates the file-based app of <paramref name="node"/> and returns its references to evaluate.
    /// </summary>
    public IReadOnlyList<WorkItem> Evaluate(ProjectNodeBuilder node, string path, string? targetFramework)
    {
        var (exitCode, output, error) = Run(path, targetFramework);
        if (exitCode != 0)
        {
            node.AddIssue(ParseError(output + "\n" + error, path));
            return [];
        }

        JsonDocument document;
        try
        {
            var start = output.IndexOf('{');
            document = JsonDocument.Parse(start < 0 ? string.Empty : output[start..]);
        }
        catch (JsonException)
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.EvaluationFailed, File: path, Code: nameof(JsonException)));
            return [];
        }

        using (document)
        {
            var properties = ReadProperties(document.RootElement);
            return Read(node, path, targetFramework, properties, document.RootElement);
        }
    }

    private IReadOnlyList<WorkItem> Read(ProjectNodeBuilder node, string path, string? targetFramework, Dictionary<string, string> properties, JsonElement root)
    {
        // The CLI process selects its SDK from its working directory, which can differ from the request's SDK.
        var toolsPath = properties.GetValueOrDefault("MSBuildToolsPath") ?? string.Empty;
        if (toolsPath.Length == 0 ||
            !ProjectGraphEvaluator.s_pathComparer.Equals(
                ProjectGraphEvaluator.GetIdentity(Path.TrimEndingDirectorySeparator(toolsPath)),
                ProjectGraphEvaluator.GetIdentity(Path.TrimEndingDirectorySeparator(input.Sdk.Directory))))
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.SdkMismatch, File: path));
            return [];
        }

        // Besides the configuration and the framework, the CLI gets no global properties: passed values reach it through
        // the environment that it inherits.
        node.AddEvaluation(
            targetFramework ?? string.Empty,
            hasRuntimeGlobalProperties: false,
            DotnetWatchProjectEvaluationProtocol.PropertyNames.ToDictionary(
                static name => name,
                name => properties.GetValueOrDefault(name) ?? string.Empty,
                StringComparer.OrdinalIgnoreCase));

        if (properties.GetValueOrDefault("TargetFramework") is { Length: > 0 } evaluatedTargetFramework)
        {
            node.AddTargetFramework(evaluatedTargetFramework);
        }

        node.AddImport(path);
        foreach (var name in s_directoryFilePropertyNames)
        {
            if (properties.GetValueOrDefault(name) is { Length: > 0 } file)
            {
                node.AddImport(file);
            }
        }

        foreach (var name in DotnetWatchProjectEvaluationProtocol.OutputPropertyNames)
        {
            node.AddOutput(Path.GetDirectoryName(path)!, properties.GetValueOrDefault(name) ?? string.Empty);
        }

        foreach (var capability in ReadItems(root, "ProjectCapability"))
        {
            node.AddCapability(capability.GetValueOrDefault("Identity") ?? string.Empty);
        }

        return ReadReferences(node, path, properties, ReadItems(root, "ProjectReference"));
    }

    private static List<WorkItem> ReadReferences(
        ProjectNodeBuilder node,
        string path,
        Dictionary<string, string> properties,
        IReadOnlyList<Dictionary<string, string>> references)
    {
        var items = new List<WorkItem>();
        if (references.Count == 0)
        {
            return items;
        }

        // Directives cannot set reference metadata or these properties, but Directory.Build.* files can. The CLI reports
        // no line for them, so the issues point at the app.
        if ((properties.GetValueOrDefault("_GlobalPropertiesToRemoveFromProjectReferences") ?? string.Empty).Trim(';', ' ').Length > 0)
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "_GlobalPropertiesToRemoveFromProjectReferences", path));
        }

        if (string.Equals(properties.GetValueOrDefault("PassOutputPathToReferencedProjects"), "false", StringComparison.OrdinalIgnoreCase))
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "PassOutputPathToReferencedProjects", path));
        }

        if (string.Equals(properties.GetValueOrDefault("ShouldUnsetParentConfigurationAndPlatform"), "true", StringComparison.OrdinalIgnoreCase))
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "ShouldUnsetParentConfigurationAndPlatform", path));
        }

        var publishProfile = properties.GetValueOrDefault("WebPublishProfileFile") ?? string.Empty;
        foreach (var reference in references)
        {
            foreach (var metadataName in DotnetWatchProjectEvaluationProtocol.ReferenceGlobalPropertyMetadataNames)
            {
                var value = reference.GetValueOrDefault(metadataName) ?? string.Empty;
                if (value.Length == 0 ||
                    (metadataName == "GlobalPropertiesToRemove" && ProjectGraphEvaluator.IsOnlyUnsetPublishProfileRemoval(value, publishProfile)))
                {
                    continue;
                }

                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, metadataName, path));
            }

            var (targetFramework, changesOtherGlobalProperties) = ProjectGraphEvaluator.ParseSetTargetFramework(
                reference.GetValueOrDefault(ProjectGraphEvaluator.SetTargetFrameworkMetadataName) ?? string.Empty);
            if (changesOtherGlobalProperties)
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, ProjectGraphEvaluator.SetTargetFrameworkMetadataName, path));
            }

            var fullPath = reference.GetValueOrDefault("FullPath") ?? string.Empty;
            if (fullPath.Length == 0 || !File.Exists(fullPath))
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceNotFound, fullPath.Length > 0 ? fullPath : reference.GetValueOrDefault("Identity"), path));
                continue;
            }

            var buildPath = ProjectGraphEvaluator.GetBuildPath(fullPath);
            node.AddReference(ProjectGraphEvaluator.GetIdentity(buildPath));
            // File-based apps take no properties in the ordinary context, so they never pass RuntimeIdentifier or
            // SelfContained as global properties.
            items.Add(new(
                buildPath,
                targetFramework,
                IsRoot: false,
                InheritsRuntimeGlobalProperties: false));
        }

        return items;
    }

    private (int ExitCode, string Output, string Error) Run(string path, string? targetFramework)
    {
        var startInfo = new ProcessStartInfo(input.Sdk.DotnetExecutablePath)
        {
            WorkingDirectory = input.Request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add("--no-restore");
        startInfo.ArgumentList.Add("-nologo");
        foreach (var name in _propertyNames)
        {
            startInfo.ArgumentList.Add($"-getProperty:{name}");
        }

        startInfo.ArgumentList.Add("-getItem:ProjectReference");
        startInfo.ArgumentList.Add("-getItem:ProjectCapability");

        // In the watcher's context, the configuration and properties reach the CLI through the environment it inherits.
        if (input.Request.Context == DotnetWatchEvaluationContext.Ordinary && input.Request.Configuration is { } configuration)
        {
            startInfo.ArgumentList.Add("--configuration");
            startInfo.ArgumentList.Add(configuration);
        }

        if (targetFramework is not null)
        {
            startInfo.ArgumentList.Add("--framework");
            startInfo.ArgumentList.Add(targetFramework);
        }

        // The CLI binds MSBuild to its own SDK, as `dotnet build` does. Without the MSBuild server it leaves no process
        // behind (SDK 11 starts one by default).
        foreach (var name in EvaluationAdapter.SdkBindingVariables)
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment["MSBUILDUSESERVER"] = "0";
        startInfo.Environment.TryAdd("DOTNET_CLI_TELEMETRY_OPTOUT", "1");
        startInfo.Environment.TryAdd("DOTNET_NOLOGO", "1");
        startInfo.Environment.TryAdd("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1");
        startInfo.Environment.TryAdd("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false");

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The .NET CLI did not start.");
        process.StandardInput.Close();

        // Both streams are read concurrently, so that neither pipe can fill up and block the CLI.
        var output = ReadBoundedAsync(process.StandardOutput);
        var error = ReadBoundedAsync(process.StandardError);
        process.WaitForExit();
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            text.Append(buffer, 0, Math.Min(count, Math.Max(0, MaxOutputChars - text.Length)));
        }

        return text.ToString();
    }

    private static Dictionary<string, string> ReadProperties(JsonElement root)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("Properties", out var values) && values.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in values.EnumerateObject())
            {
                properties[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : string.Empty;
            }
        }

        return properties;
    }

    private static List<Dictionary<string, string>> ReadItems(JsonElement root, string itemType)
    {
        var items = new List<Dictionary<string, string>>();
        if (root.TryGetProperty("Items", out var itemTypes) &&
            itemTypes.ValueKind == JsonValueKind.Object &&
            itemTypes.TryGetProperty(itemType, out var values) &&
            values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray().Where(static value => value.ValueKind == JsonValueKind.Object))
            {
                items.Add(value.EnumerateObject()
                    .Where(static metadata => metadata.Value.ValueKind == JsonValueKind.String)
                    .ToDictionary(static metadata => metadata.Name, static metadata => metadata.Value.GetString()!, StringComparer.OrdinalIgnoreCase));
            }
        }

        return items;
    }

    // Takes the location and code of the first error and drops its message, which can contain property values. Errors look
    // like these (directive errors have a line but no code; MSBuild errors have a code, and a location when one is known):
    //   /src/app/app.cs(2): error: The property directive needs to have two parts separated by '=' like '#:property PropertyName=PropertyValue'.
    //   /src/app/Directory.Build.props(4,5): error MSB4025: The project file could not be loaded. ...
    //   MSBUILD : error MSB4019: The imported project "/src/app/missing.props" was not found. ...  /src/app/app.cs.csproj
    internal static DotnetWatchProjectIssue ParseError(string output, string path)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (LocatedErrorRegex().Match(line) is { Success: true } located)
            {
                return new(
                    DotnetWatchProjectIssueKind.EvaluationFailed,
                    File: located.Groups["file"].Value,
                    Line: int.TryParse(located.Groups["line"].Value, out var lineNumber) ? lineNumber : null,
                    Column: int.TryParse(located.Groups["column"].Value, out var column) ? column : null,
                    Code: located.Groups["code"].Success ? located.Groups["code"].Value : null);
            }

            if (UnlocatedErrorRegex().Match(line) is { Success: true } unlocated)
            {
                return new(DotnetWatchProjectIssueKind.EvaluationFailed, File: path, Code: unlocated.Groups["code"].Value);
            }
        }

        return new(DotnetWatchProjectIssueKind.EvaluationFailed, File: path);
    }

    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+)(?:,(?<column>\d+))?\)\s*:\s*error(?:\s+(?<code>[A-Za-z]+\d+))?\s*:")]
    private static partial Regex LocatedErrorRegex();

    [GeneratedRegex(@"^MSBUILD\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:")]
    private static partial Regex UnlocatedErrorRegex();
}
