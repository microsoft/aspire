// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Evaluates the graph of a request's roots: every project they reference, in the build context that the reference
/// protocol of MSBuild's common targets gives each one, without restoring, building, or running a target.
/// </summary>
/// <remarks>
/// Project files are evaluated with <see cref="Project"/>; file-based apps are evaluated by the .NET CLI
/// (<see cref="FileBasedAppEvaluator"/>).
/// </remarks>
internal sealed class ProjectGraphEvaluator
{
    internal static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// The <c>ProjectReference</c> metadata that selects a reference's framework (see <see cref="ParseSetTargetFramework"/>).
    /// </summary>
    internal const string SetTargetFrameworkMetadataName = "SetTargetFramework";

    // The common targets ask a reference for its frameworks without these global properties of the project that
    // references it, and then build it without TargetFramework (or with the framework that SetTargetFramework selects)
    // and, when that first evaluation says the reference is RID-agnostic, without RuntimeIdentifier and SelfContained
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1861-L1871,
    // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1966-L1983).
    //
    // A reference that skips this negotiation keeps the referencing project's values: one with
    // SkipGetTargetFrameworkProperties=true keeps all three, and one with SetTargetFramework keeps RuntimeIdentifier and
    // SelfContained (its framework is the one that it selects), unless the referencing project sets
    // EnableDynamicPlatformResolution=true
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1845-L1853,
    // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1987-L1990).
    // Evaluation doesn't follow that, so such a reference can report another framework or runtime than it builds with.
    // What it then writes still overlaps what is reported. An inherited framework that the reference doesn't declare fails
    // its build, because restore covers only the frameworks that a project declares (NETSDK1005), and a multi-targeted
    // reference is evaluated in every framework that it declares. An inherited runtime identifier builds into a subfolder
    // of a reported folder (bin/Debug/net10.0/linux-x64/). In the artifacts layout it builds into a sibling instead
    // (artifacts/bin/Lib/debug_linux-x64/ next to artifacts/bin/Lib/debug/), but each project that the layout builds there
    // also writes into the reported artifacts/obj/Lib/.
    private static readonly string[] s_nonInheritedGlobalProperties = ["TargetFramework", "RuntimeIdentifier", "SelfContained"];
    private static readonly string[] s_runtimeGlobalPropertyNames = ["RuntimeIdentifier", "SelfContained"];

    private readonly DotnetWatchEvaluationInput _input;
    private readonly DotnetWatchEvaluationRequest _request;
    private readonly Dictionary<string, string> _rootGlobalProperties;
    private readonly Dictionary<string, string> _referenceGlobalProperties;
    private readonly Dictionary<string, string> _runtimeGlobalProperties;
    private readonly Dictionary<string, ProjectNodeBuilder> _nodes = new(s_pathComparer);

    // Build paths and their physical identities: references repeat, and resolving symbolic links touches the disk.
    private readonly Dictionary<string, string> _identities = new(StringComparer.Ordinal);

    // The build contexts that the traversal has visited. MSBuild builds a project once per project path, which it
    // compares case-insensitively on every platform, and set of global properties
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Build/BackEnd/Shared/ConfigurationMetadata.cs#L162-L171).
    // Every evaluation here has the request's other global properties, because reference metadata that changes them is
    // reported as an issue instead of followed, so a context is the project's build path, the framework that it gets as a
    // global property, and its runtime global properties. A root has the request's runtime global properties
    // unconditionally, while a reference that inherits them keeps them only if it is not RID-agnostic, so the key tells
    // the two apart. A root that such a reference reaches in the root's framework is then evaluated twice when it keeps
    // them, and the second evaluation reports nothing new: a node keeps one evaluation per context.
    private readonly HashSet<EvaluationKey> _evaluations = [];

    // The first spelling of each visited build path, by which paths that MSBuild takes for one project are found.
    private readonly Dictionary<string, string> _buildPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<WorkItem> _pending = new();
    private readonly string? _rootTargetFramework;
    private FileBasedAppEvaluator? _fileBasedApps;

    public ProjectGraphEvaluator(DotnetWatchEvaluationInput input)
    {
        _input = input;
        _request = input.Request;

        string? passedTargetFramework = null;

        // Aspire's ordinary builds pass the configuration and the properties as global properties, which project files
        // cannot change, and the properties also as environment variables; whatever the watcher gets, it gets through its
        // environment only. The client starts this process with the properties (and, for the watcher, the configuration)
        // in its environment, so only the global properties differ: in the watcher's context, projects evaluate with none
        // but a selected target framework.
        _rootGlobalProperties = new(StringComparer.OrdinalIgnoreCase);
        if (_request.Context == DotnetWatchEvaluationContext.Ordinary)
        {
            if (_request.Configuration is { } configuration)
            {
                _rootGlobalProperties["Configuration"] = ProjectCollection.Escape(configuration);
            }

            foreach (var (name, value) in _request.Properties)
            {
                // Global property values are escaped: MSBuild unescapes them once, so a value such as "one;two%3B$(Other)"
                // stays literal instead of becoming a list or a property expansion.
                _rootGlobalProperties[name] = ProjectCollection.Escape(value);
                if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                {
                    passedTargetFramework = value;
                }
            }

            // When the command line passes no configuration, the build, run, and test commands of SDK 11 pass the value of
            // a Configuration environment variable that isn't empty or white space as the global property instead, which
            // project files then cannot change, for example for an AddMsTest resource without a configuration
            // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Cli/Microsoft.DotNet.Cli.Definitions/Common/CommonOptions.cs#L199-L210).
            // SDK 10 keeps it an environment value. File-based apps are evaluated by those commands, so they follow the
            // same rule without this.
            if (!_rootGlobalProperties.ContainsKey("Configuration") &&
                DefaultsConfigurationFromEnvironment(input.Sdk.Version) &&
                Environment.GetEnvironmentVariable("Configuration") is { } inheritedConfiguration &&
                !string.IsNullOrWhiteSpace(inheritedConfiguration))
            {
                _rootGlobalProperties["Configuration"] = ProjectCollection.Escape(inheritedConfiguration);
            }
        }

        // A root gets the request's framework as a global property or, in the ordinary context, a passed TargetFramework
        // (a client never passes both). References inherit neither, so a root's evaluation names it as its selected
        // framework, which tells the root's context apart from the context of the same project as a reference.
        _rootTargetFramework = _request.TargetFramework ?? passedTargetFramework;

        _referenceGlobalProperties = new(_rootGlobalProperties, StringComparer.OrdinalIgnoreCase);
        foreach (var name in s_nonInheritedGlobalProperties)
        {
            _referenceGlobalProperties.Remove(name);
        }

        _runtimeGlobalProperties = new(StringComparer.OrdinalIgnoreCase);
        foreach (var name in s_runtimeGlobalPropertyNames)
        {
            if (_rootGlobalProperties.TryGetValue(name, out var value))
            {
                _runtimeGlobalProperties[name] = value;
            }
        }
    }

    public DotnetWatchEvaluationOutput Evaluate()
    {
        foreach (var root in _request.Roots)
        {
            _pending.Enqueue(new(GetBuildPath(root), _rootTargetFramework, IsRoot: true, InheritsRuntimeGlobalProperties: false));
        }

        using var collection = new ProjectCollection();
        while (_pending.TryDequeue(out var item))
        {
            // Before the check for visited contexts, which ignores case: on a case-sensitive file system, a path that differs
            // only in case from a visited one can be missing or another file, and still needs a node of its own.
            var node = GetNode(item.Path);
            if (!File.Exists(item.Path))
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ProjectNotFound, File: item.Path));
                continue;
            }

            if (!_buildPaths.TryAdd(item.Path, item.Path) &&
                !s_pathComparer.Equals(GetCachedIdentity(_buildPaths[item.Path]), GetCachedIdentity(item.Path)))
            {
                // MSBuild takes both files for one project and builds only one of them, so evaluating this one would
                // report values that the build does not use.
                node.AddIssue(new(DotnetWatchProjectIssueKind.AliasedProject, Name: item.Path, File: _buildPaths[item.Path]));
                continue;
            }

            if (!_evaluations.Add(new(item.Path, item.TargetFramework ?? string.Empty, item.IsRoot && _runtimeGlobalProperties.Count > 0, item.InheritsRuntimeGlobalProperties)))
            {
                continue;
            }

            if (item.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                _fileBasedApps ??= new(_input);
                foreach (var reference in _fileBasedApps.Evaluate(node, item.Path, item.TargetFramework))
                {
                    _pending.Enqueue(reference);
                }
            }
            else
            {
                EvaluateProjectFile(collection, node, item);
            }
        }

        var sdk = Path.GetDirectoryName(typeof(Project).Assembly.Location)!;
        var imports = new ImportTable();
        List<DotnetWatchEvaluatedProject> projects = [.. _nodes.Values.Select(node => node.Build(imports))];
        return new(
            DotnetWatchProjectEvaluationProtocol.Version,
            new(sdk, _input.Sdk.DotnetExecutablePath, _input.Sdk.Version),
            [.. imports.Paths],
            projects,
            Error: null);
    }

    // The path at which MSBuild builds a project: the full path that the build names it by, with the separators of the
    // current platform and symbolic links kept. MSBuild derives $(MSBuildProjectDirectory), the search for
    // Directory.Build.* files, and relative imports and references from it, so a project reached through a link reads
    // the files above the link, not those above the link's target. FullPath metadata is such a path.
    internal static string GetBuildPath(string path) =>
        Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

    // The physical identity of a project, which nodes and reported references use: its build path with symbolic links
    // and the on-disk casing resolved, so that two spellings of one project are one node.
    internal static string GetIdentity(string path) =>
        PathNormalizer.ResolveToFilesystemPath(GetBuildPath(path));

    // The common targets pass a ProjectReference's SetTargetFramework metadata, after SetConfiguration and SetPlatform, as
    // the Properties of the MSBuild task that builds the reference
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L2169-L2177),
    // so every assignment in it becomes a global property of that build. Usually it selects only the framework, possibly
    // with surrounding separators:
    //   TargetFramework=net8.0
    //   TargetFramework=net8.0;
    // The task trims names and values, applies the assignments in order, so the last framework wins, and appends an entry
    // without '=' to the previous value
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Shared/PropertyParser.cs#L94-L183).
    // Evaluation follows the framework; anything else, such as "TargetFramework=net8.0;Flavor=Special", an empty framework,
    // or a second framework, changes global properties of the reference in a way that it does not follow.
    internal static (string? TargetFramework, bool ChangesOtherGlobalProperties) ParseSetTargetFramework(string setTargetFramework)
    {
        string? targetFramework = null;
        var frameworks = 0;
        var changesOtherGlobalProperties = false;
        foreach (var assignment in setTargetFramework.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = assignment.IndexOf('=');
            if (separator > 0 && assignment[..separator].Trim().Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
            {
                targetFramework = assignment[(separator + 1)..].Trim();
                frameworks++;
            }
            else
            {
                changesOtherGlobalProperties = true;
            }
        }

        return (
            string.IsNullOrEmpty(targetFramework) ? null : targetFramework,
            changesOtherGlobalProperties || frameworks > 1 || targetFramework is { Length: 0 });
    }

    // The Web SDK gives every project reference GlobalPropertiesToRemove=";WebPublishProfileFile", so that a publish
    // profile of the web project does not flow into its references. Without a selected profile, removing it changes
    // nothing; any other removal does.
    internal static bool IsOnlyUnsetPublishProfileRemoval(string globalPropertiesToRemove, string webPublishProfileFile) =>
        string.IsNullOrEmpty(webPublishProfileFile) &&
        globalPropertiesToRemove.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(static name => name.Equals("WebPublishProfileFile", StringComparison.OrdinalIgnoreCase));

    // Whether the CLI of an SDK defaults --configuration to a Configuration environment variable, which it does from
    // 11.0.100-preview.7 on (https://github.com/dotnet/sdk/pull/55431, backported to preview 7 by
    // https://github.com/dotnet/sdk/pull/55452). SDK versions look like these:
    //   10.0.405
    //   11.0.100-preview.7.26381.103
    //   11.0.100-rc.2.26504.105
    // Prerelease labels compare as in SemVer: "alpha" and "preview" sort before "rc", and "rtm" and "servicing" after it.
    internal static bool DefaultsConfigurationFromEnvironment(string sdkVersion)
    {
        var separator = sdkVersion.IndexOf('-');
        if (!Version.TryParse(separator < 0 ? sdkVersion : sdkVersion[..separator], out var version))
        {
            return false;
        }

        var firstVersion = new Version(11, 0, 100);
        if (version != firstVersion || separator < 0)
        {
            return version >= firstVersion;
        }

        var labels = sdkVersion[(separator + 1)..].Split('.');
        return labels[0] == "preview"
            ? labels.Length > 1 && int.TryParse(labels[1], NumberStyles.None, CultureInfo.InvariantCulture, out var preview) && preview >= 7
            : string.CompareOrdinal(labels[0], "rc") >= 0;
    }

    private ProjectNodeBuilder GetNode(string buildPath)
    {
        var identity = GetCachedIdentity(buildPath);
        if (!_nodes.TryGetValue(identity, out var node))
        {
            if (_nodes.Count >= DotnetWatchProjectEvaluationProtocol.MaxProjects)
            {
                throw new ProtocolLimitException(DotnetWatchEvaluationOutputErrorKind.TooManyProjects);
            }

            node = new(identity);
            _nodes.Add(identity, node);
        }

        node.AddBuildPath(buildPath);
        return node;
    }

    private string GetCachedIdentity(string buildPath)
    {
        if (!_identities.TryGetValue(buildPath, out var identity))
        {
            identity = GetIdentity(buildPath);
            _identities.Add(buildPath, identity);
        }

        return identity;
    }

    private void EvaluateProjectFile(ProjectCollection collection, ProjectNodeBuilder node, WorkItem item)
    {
        var globalProperties = new Dictionary<string, string>(item.IsRoot ? _rootGlobalProperties : _referenceGlobalProperties, StringComparer.OrdinalIgnoreCase);
        if (item.TargetFramework is { } targetFramework)
        {
            globalProperties["TargetFramework"] = ProjectCollection.Escape(targetFramework);
        }

        if (Load(collection, node, item.Path, globalProperties) is not { } project)
        {
            return;
        }

        var hasRuntimeGlobalProperties = item.IsRoot && _runtimeGlobalProperties.Count > 0;

        // A reference of a project that has RuntimeIdentifier or SelfContained as global properties gets them too unless
        // the evaluation without them says it is RID-agnostic. An outer build is never built as a reference (each of its
        // frameworks is), so only inner and single-framework evaluations are decided.
        if (item.InheritsRuntimeGlobalProperties && !IsOuterBuild(project) && !IsRidAgnostic(project))
        {
            collection.UnloadProject(project);
            foreach (var (name, value) in _runtimeGlobalProperties)
            {
                globalProperties[name] = value;
            }

            if (Load(collection, node, item.Path, globalProperties) is not { } withRuntimeGlobalProperties)
            {
                return;
            }

            project = withRuntimeGlobalProperties;
            hasRuntimeGlobalProperties = true;
        }

        try
        {
            ReadProject(project, node, item, hasRuntimeGlobalProperties);
        }
        finally
        {
            // A Project keeps its XML and property history; unloading it keeps large graphs from holding every evaluation.
            collection.UnloadProject(project);
        }
    }

    private static Project? Load(ProjectCollection collection, ProjectNodeBuilder node, string path, Dictionary<string, string> globalProperties)
    {
        try
        {
            return new Project(path, globalProperties, toolsVersion: null, collection);
        }
        catch (InvalidProjectFileException ex)
        {
            node.AddIssue(new(
                DotnetWatchProjectIssueKind.EvaluationFailed,
                File: ex.ProjectFile,
                Line: ex.LineNumber > 0 ? ex.LineNumber : null,
                Column: ex.ColumnNumber > 0 ? ex.ColumnNumber : null,
                Code: ex.ErrorCode));
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            node.AddIssue(new(DotnetWatchProjectIssueKind.EvaluationFailed, File: path, Code: ex.GetType().FullName));
            return null;
        }
    }

    private static bool IsOuterBuild(Project project) =>
        project.GetPropertyValue("TargetFramework").Length == 0 && project.GetPropertyValue("TargetFrameworks").Length > 0;

    // The .NET SDK sets IsRidAgnostic: false for executables and for projects with runtime identifiers (which the
    // environment can provide), true otherwise. Without it, the common targets treat a project without runtime
    // identifiers as RID-agnostic, and they keep the global properties only for a value of 'false'
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L2060-L2068,
    // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets#L122-L131).
    private static bool IsRidAgnostic(Project project) =>
        project.GetPropertyValue("IsRidAgnostic") is { Length: > 0 } value
            ? !value.Equals("false", StringComparison.OrdinalIgnoreCase)
            : project.GetPropertyValue("RuntimeIdentifier").Length == 0 && project.GetPropertyValue("RuntimeIdentifiers").Length == 0;

    private void ReadProject(Project project, ProjectNodeBuilder node, WorkItem item, bool hasRuntimeGlobalProperties)
    {
        node.AddEvaluation(
            item.TargetFramework ?? string.Empty,
            hasRuntimeGlobalProperties,
            DotnetWatchProjectEvaluationProtocol.PropertyNames.ToDictionary(static name => name, project.GetPropertyValue, StringComparer.OrdinalIgnoreCase));

        var targetFramework = project.GetPropertyValue("TargetFramework");
        if (targetFramework.Length > 0)
        {
            node.AddTargetFramework(targetFramework);
        }

        node.AddImport(project.FullPath);
        foreach (var import in project.Imports)
        {
            node.AddImport(import.ImportedProject.FullPath);
        }

        foreach (var name in DotnetWatchProjectEvaluationProtocol.OutputPropertyNames)
        {
            node.AddOutput(project.DirectoryPath, project.GetPropertyValue(name));
        }

        foreach (var capability in project.GetItems("ProjectCapability"))
        {
            node.AddCapability(capability.EvaluatedInclude);
        }

        ReadRunTargets(project, node);
        ReadReferenceTargets(project, node);
        ReadReferences(project, node, hasRuntimeGlobalProperties);

        // An outer build: MSBuild builds the project once per framework (each with TargetFramework as a global property),
        // and a reference builds the framework that is nearest to the referencing project's. Every framework is evaluated,
        // so the node unites the outputs of all of them instead of computing the nearest one.
        var targetFrameworks = project.GetPropertyValue("TargetFrameworks");
        if (targetFramework.Length == 0 && targetFrameworks.Length > 0)
        {
            if (item.IsRoot)
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.MultiTargetedRoot, File: project.FullPath));
            }

            foreach (var framework in targetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _pending.Enqueue(item with { TargetFramework = framework });
            }
        }
    }

    // `dotnet run --no-build` runs ComputeRunArguments, which the SDK defines empty as an extension point
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets#L1466-L1482),
    // while evaluation reads RunCommand, RunArguments, and RunWorkingDirectory without running targets. A project that
    // gives it a body or dependencies, or attaches a target to it, can change those values when it runs. The SDK's own
    // _CheckRunCommandSupported (SDK 11 and later) runs after it and only validates, so its definition in the SDK is
    // exempt; a project target with that name is not.
    private static void ReadRunTargets(Project project, ProjectNodeBuilder node)
    {
        const string computeRunArguments = "ComputeRunArguments";
        foreach (var (name, target) in project.Targets)
        {
            var customized = name.Equals(computeRunArguments, StringComparison.OrdinalIgnoreCase) &&
                (target.Children.Count > 0 || !string.IsNullOrWhiteSpace(target.DependsOnTargets));
            if (!customized && !IsSdkRunCommandCheck(name, target.FullPath, project))
            {
                customized = new[] { target.BeforeTargets, target.AfterTargets }.Any(hooks =>
                    project.ExpandString(hooks).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Contains(computeRunArguments, StringComparer.OrdinalIgnoreCase));
            }

            if (customized)
            {
                node.AddIssue(new(
                    DotnetWatchProjectIssueKind.CustomRunTarget,
                    Name: name,
                    File: target.FullPath,
                    Line: target.Location.Line > 0 ? target.Location.Line : null,
                    Column: target.Location.Column > 0 ? target.Location.Column : null));
            }
        }
    }

    private static bool IsSdkRunCommandCheck(string name, string file, Project project)
    {
        if (!name.Equals("_CheckRunCommandSupported", StringComparison.Ordinal) || string.IsNullOrEmpty(file))
        {
            return false;
        }

        var sdkDirectory = Path.TrimEndingDirectorySeparator(project.GetPropertyValue("MSBuildToolsPath")) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(file).StartsWith(sdkDirectory, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    // The common targets build the ProjectReference items that exist when AssignProjectConfiguration runs
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1612-L1613),
    // so a target that runs before then can add references, or change the build context of existing ones, without
    // evaluation seeing it. Running targets would run project code, so the body of every target is read instead:
    //   <Target Name="AddGenerated" BeforeTargets="PrepareForBuild">
    //     <ItemGroup><ProjectReference Include="../Generated/Generated.csproj" /></ItemGroup>
    //   </Target>
    //   <Target Name="BuildReferencesInRelease" BeforeTargets="AssignProjectConfiguration">
    //     <ItemGroup><ProjectReference><SetConfiguration>Configuration=Release</SetConfiguration></ProjectReference></ItemGroup>
    //   </Target>
    //   <CreateItem Include="../Generated/Generated.csproj"><Output TaskParameter="Include" ItemName="ProjectReference" /></CreateItem>
    // Whether a target runs, and with which values, is unknown without running it, so each one counts. Removing references
    // only makes evaluation report references that the build skips, and other metadata leaves the build context alone.
    // An item element names its item type literally, but MSBuild expands and unescapes the item name of a task output
    // only when the task runs
    // (https://github.com/dotnet/msbuild/blob/8b7439e7423993b37d4c4c7c89d96f42d7d044ee/src/Build/BackEnd/Components/RequestBuilder/TaskBuilder.cs#L1186),
    // so an escaped name counts as the name it stands for, and a name with an expression counts as ProjectReference:
    //   <Output TaskParameter="Include" ItemName="Project%52eference" />
    //   <Output TaskParameter="Include" ItemName="$(GeneratedItemType)" />
    // Expressions in the targets of NuGet packages do not count: packages use them to give each item an item type of its
    // own, such as XliffTasks' ItemName="%(Xlf.XlfOutputItem)", which every project that imports XliffTasks would
    // otherwise report. A package's ProjectReference outputs still count.
    // Targets of the .NET installation are trusted: the SDK adds transitive references, which evaluation follows anyway
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.PackageDependencyResolution.targets#L489-L495),
    // and keeps the output assembly of JavaScript projects out of references
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1568-L1575).
    // Projects that a target builds without ProjectReference items, through the MSBuild task or Exec, are not detected,
    // and neither are references that a package's target adds through an item name with an expression.
    private static void ReadReferenceTargets(Project project, ProjectNodeBuilder node)
    {
        // MSBuildToolsPath is the SDK folder, <installation>/sdk/<version>/, and workload packs are in <installation>/packs/.
        var installationDirectory = Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(project.GetPropertyValue("MSBuildToolsPath"))));
        // Restore writes both properties into nuget.g.props: the global packages folder, and it with the fallback folders.
        // Before the first restore they are empty, and the only packages that a project can import are MSBuild SDKs, whose
        // folders MSBuild knows: it resolves such an SDK to <global packages folder>/<id>/<version>/Sdk/.
        string[] packageFolders =
        [
            project.GetPropertyValue("NuGetPackageRoot"),
            .. project.GetPropertyValue("NuGetPackageFolders").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            .. project.Imports
                .Select(static import => import.SdkResult?.Path)
                .OfType<string>()
                .Select(static path => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal),
        ];
        foreach (var (name, target) in project.Targets)
        {
            if (IsInDirectory(target.FullPath, installationDirectory))
            {
                continue;
            }

            var countsExpressions = !packageFolders.Any(folder => IsInDirectory(target.FullPath, folder));
            foreach (var child in target.Children)
            {
                if (child is ProjectTaskInstance task)
                {
                    foreach (var output in task.Outputs.OfType<ProjectTaskOutputItemInstance>())
                    {
                        if (IsProjectReference(ProjectCollection.Unescape(output.ItemType)) || (countsExpressions && HasExpression(output.ItemType)))
                        {
                            node.AddIssue(CreateIssue(DotnetWatchProjectIssueKind.TargetAddsReferences, name, output.Location));
                        }
                    }
                }
                else if (child is ProjectItemGroupTaskInstance itemGroup)
                {
                    foreach (var item in itemGroup.Items.Where(static item => IsProjectReference(item.ItemType)))
                    {
                        if (item.Include.Length > 0)
                        {
                            node.AddIssue(CreateIssue(DotnetWatchProjectIssueKind.TargetAddsReferences, name, item.Location));
                        }
                        else if (item.Remove.Length == 0)
                        {
                            // An update of the existing references. Removing metadata counts too, because without
                            // SetTargetFramework a reference negotiates its framework instead.
                            foreach (var metadata in item.Metadata.Where(static metadata => IsBuildContextMetadata(metadata.Name)))
                            {
                                node.AddIssue(CreateIssue(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, metadata.Name, metadata.Location));
                            }

                            if (item.RemoveMetadata.Length > 0)
                            {
                                node.AddIssue(CreateIssue(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, nameof(item.RemoveMetadata), item.Location));
                            }

                            if (item.KeepMetadata.Length > 0)
                            {
                                node.AddIssue(CreateIssue(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, nameof(item.KeepMetadata), item.Location));
                            }
                        }
                    }
                }
            }
        }

        static bool IsProjectReference(string itemType) => itemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase);

        // A property, an item list, or item metadata: $(Name), @(Type), %(Name) or %(Type.Name).
        static bool HasExpression(string value) =>
            value.Contains("$(", StringComparison.Ordinal) ||
            value.Contains("@(", StringComparison.Ordinal) ||
            value.Contains("%(", StringComparison.Ordinal);

        static bool IsBuildContextMetadata(string name) =>
            name.Equals(SetTargetFrameworkMetadataName, StringComparison.OrdinalIgnoreCase) ||
            DotnetWatchProjectEvaluationProtocol.ReferenceGlobalPropertyMetadataNames.Contains(name, StringComparer.OrdinalIgnoreCase);

        static DotnetWatchProjectIssue CreateIssue(DotnetWatchProjectIssueKind kind, string name, ElementLocation location) =>
            new(kind, name, location.File, location.Line > 0 ? location.Line : null, location.Column > 0 ? location.Column : null);
    }

    // Whether a file is inside a directory, compared as the file system compares paths (case-insensitively, except on
    // Linux). An unknown directory contains nothing.
    private static bool IsInDirectory(string file, string? directory) =>
        !string.IsNullOrEmpty(file) &&
        !string.IsNullOrWhiteSpace(directory) &&
        Path.GetFullPath(file).StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private void ReadReferences(Project project, ProjectNodeBuilder node, bool hasRuntimeGlobalProperties)
    {
        var references = project.GetItems("ProjectReference");
        if (references.Count == 0)
        {
            return;
        }

        // Properties of the referencing project through which the common targets remove global properties from every
        // reference: _GlobalPropertiesToRemoveFromProjectReferences, which a target extends with OutputPath when
        // PassOutputPathToReferencedProjects is false, and ShouldUnsetParentConfigurationAndPlatform, which keeps the
        // configuration and platform away from references
        // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L832-L836,
        // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L1599-L1600).
        if (project.GetPropertyValue("_GlobalPropertiesToRemoveFromProjectReferences").Trim(';', ' ').Length > 0)
        {
            AddPropertyIssue(project, node, "_GlobalPropertiesToRemoveFromProjectReferences");
        }

        if (project.GetPropertyValue("PassOutputPathToReferencedProjects").Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            AddPropertyIssue(project, node, "PassOutputPathToReferencedProjects");
        }

        if (project.GetPropertyValue("ShouldUnsetParentConfigurationAndPlatform").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            AddPropertyIssue(project, node, "ShouldUnsetParentConfigurationAndPlatform");
        }

        var publishProfile = project.GetPropertyValue("WebPublishProfileFile");
        foreach (var reference in references)
        {
            var location = reference.Xml.Location;
            int? line = location.Line > 0 ? location.Line : null;
            int? column = location.Column > 0 ? location.Column : null;
            foreach (var metadataName in DotnetWatchProjectEvaluationProtocol.ReferenceGlobalPropertyMetadataNames)
            {
                var value = reference.GetMetadataValue(metadataName);
                if (value.Length == 0 ||
                    (metadataName == "GlobalPropertiesToRemove" && IsOnlyUnsetPublishProfileRemoval(value, publishProfile)))
                {
                    continue;
                }

                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, metadataName, location.File, line, column));
            }

            var (targetFramework, changesOtherGlobalProperties) = ParseSetTargetFramework(reference.GetMetadataValue(SetTargetFrameworkMetadataName));
            if (changesOtherGlobalProperties)
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, SetTargetFrameworkMetadataName, location.File, line, column));
            }

            var fullPath = reference.GetMetadataValue("FullPath");
            if (fullPath.Length == 0 || !File.Exists(fullPath))
            {
                node.AddIssue(new(DotnetWatchProjectIssueKind.ReferenceNotFound, fullPath.Length > 0 ? fullPath : reference.EvaluatedInclude, location.File, line, column));
                continue;
            }

            var buildPath = GetBuildPath(fullPath);
            node.AddReference(GetCachedIdentity(buildPath));
            _pending.Enqueue(new(buildPath, targetFramework, IsRoot: false, hasRuntimeGlobalProperties));
        }
    }

    private static void AddPropertyIssue(Project project, ProjectNodeBuilder node, string name)
    {
        var location = project.GetProperty(name)?.Xml?.Location;
        node.AddIssue(new(
            DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties,
            name,
            location?.File ?? project.FullPath,
            location?.Line > 0 ? location.Line : null,
            location?.Column > 0 ? location.Column : null));
    }

    // A build context of the traversal. The build path compares case-insensitively, as MSBuild compares project paths;
    // the framework is a global property value, which MSBuild compares ordinally.
    private readonly record struct EvaluationKey(string BuildPath, string TargetFramework, bool HasRequestRuntimeGlobalProperties, bool InheritsRuntimeGlobalProperties)
    {
        public bool Equals(EvaluationKey other) =>
            string.Equals(BuildPath, other.BuildPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(TargetFramework, other.TargetFramework, StringComparison.Ordinal) &&
            HasRequestRuntimeGlobalProperties == other.HasRequestRuntimeGlobalProperties &&
            InheritsRuntimeGlobalProperties == other.InheritsRuntimeGlobalProperties;

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(BuildPath),
            TargetFramework,
            HasRequestRuntimeGlobalProperties,
            InheritsRuntimeGlobalProperties);
    }
}

/// <summary>
/// A project to evaluate: the path at which the build builds it, the target framework that it gets as a global property
/// (for a root, the request's or a passed one, or for an inner build of a multi-targeted root, one of its frameworks),
/// whether it is a root of the request, and whether the project that references it has the request's RuntimeIdentifier
/// or SelfContained as global properties.
/// </summary>
internal sealed record WorkItem(string Path, string? TargetFramework, bool IsRoot, bool InheritsRuntimeGlobalProperties);
