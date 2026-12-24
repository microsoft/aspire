// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Path identity, output sharing, comparison, and build-context checks over evaluated project graphs
/// (<see cref="DotnetWatchProjectGraphResult"/>).
/// </summary>
internal static class DotnetWatchProjectGraph
{
    private const int MaxReportedDifferences = 8;

    /// <summary>
    /// Gets the only properties that the watcher gets: for a file-based app, <c>StartupHookSupport</c> and
    /// <c>MetadataUpdaterSupport</c>, so that the hot reload agent can load (the file-based app defaults turn both off).
    /// Only the app's runtime configuration uses them, so <see cref="FindBuildContextProblems"/> checks them on the root
    /// only.
    /// </summary>
    public static IReadOnlyList<string> FileBasedAppAdaptationPropertyNames { get; } = ["StartupHookSupport", "MetadataUpdaterSupport"];

    /// <summary>
    /// Gets the comparer for normalized paths: ordinal, except on Windows. Normalization resolves the on-disk casing on
    /// macOS and Windows, so case-sensitive macOS volumes keep distinct paths distinct.
    /// </summary>
    public static StringComparer PathComparer => StringComparers.FileSystemPath;

    /// <summary>
    /// Returns the identity of a path: the full path with separators of the current platform, symbolic links resolved,
    /// the casing of existing segments as on disk, and no trailing separator. On macOS, temporary folders resolve to
    /// <c>/private/var/...</c>. Evaluated graphs identify their projects, imports, and outputs by it; evaluation itself
    /// uses <see cref="GetBuildPath"/>.
    /// </summary>
    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveToFilesystemPath(Path.GetFullPath(ReplaceSeparators(path))));

    /// <summary>
    /// Returns the path at which a build builds a project: the full path with separators of the current platform, with
    /// symbolic links and the caller's casing kept. MSBuild derives the project directory, the <c>Directory.Build.*</c>
    /// files that apply, and relative references from it, so a project is evaluated at this path.
    /// </summary>
    public static string GetBuildPath(string path) => Path.GetFullPath(ReplaceSeparators(path));

    /// <summary>
    /// Returns <see cref="Normalize"/> of <paramref name="path"/>, which MSBuild evaluated relative to
    /// <paramref name="directory"/> when it is not absolute.
    /// </summary>
    public static string NormalizeRelative(string path, string directory) =>
        Normalize(Path.GetFullPath(ReplaceSeparators(path), directory));

    /// <summary>
    /// Returns whether the normalized path <paramref name="path"/> is <paramref name="directory"/> or inside it.
    /// </summary>
    /// <remarks>
    /// Outputs often do not exist yet, so normalization cannot recover their on-disk casing. On macOS, where most volumes
    /// are case-insensitive, such paths are compared case-insensitively, which can group two folders that a
    /// case-sensitive volume keeps apart but never misses two spellings of one folder.
    /// </remarks>
    public static bool ContainsPath(string directory, string path)
    {
        var comparison = OperatingSystem.IsWindows() ||
            (OperatingSystem.IsMacOS() && (!Path.Exists(directory) || !Path.Exists(path)))
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        // A filesystem root keeps its separator when trimmed (/ or C:\), and must not get a second one.
        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        var prefix = Path.EndsInDirectorySeparator(trimmed) ? trimmed : trimmed + Path.DirectorySeparatorChar;
        return string.Equals(trimmed, Path.TrimEndingDirectorySeparator(path), comparison) ||
            path.StartsWith(prefix, comparison);
    }

    /// <summary>
    /// Returns whether two graphs share a physical project, or an output of one is inside an output of the other, so
    /// their builds can write the same files.
    /// </summary>
    public static bool SharesOutputs(DotnetWatchProjectGraphResult left, DotnetWatchProjectGraphResult right)
    {
        if (SharedProjects(left, right).Count > 0)
        {
            return true;
        }

        var rightOutputs = right.Projects.Values.SelectMany(static project => project.Outputs).ToList();
        return left.Projects.Values
            .SelectMany(static project => project.Outputs)
            .Any(leftOutput => rightOutputs.Any(rightOutput => ContainsPath(leftOutput, rightOutput) || ContainsPath(rightOutput, leftOutput)));
    }

    /// <summary>
    /// Returns the physical projects that both graphs contain, in order.
    /// </summary>
    public static IReadOnlyList<string> SharedProjects(DotnetWatchProjectGraphResult left, DotnetWatchProjectGraphResult right) =>
        [.. left.Projects.Keys.Where(right.Projects.ContainsKey).Order(PathComparer)];

    /// <summary>
    /// Returns the projects that <paramref name="root"/> builds: itself and every project it references, directly or not.
    /// </summary>
    public static IReadOnlyList<string> GetClosure(DotnetWatchProjectGraphResult graph, string root)
    {
        var closure = new List<string>();
        var visited = new HashSet<string>(PathComparer);
        var pending = new Stack<string>();
        pending.Push(Normalize(root));
        while (pending.TryPop(out var path))
        {
            if (!visited.Add(path) || !graph.Projects.TryGetValue(path, out var node))
            {
                continue;
            }

            closure.Add(path);
            foreach (var reference in node.References.Reverse())
            {
                pending.Push(reference);
            }
        }

        return closure;
    }

    /// <summary>
    /// Compares a graph with the graph that another build of the same roots evaluates, for example the build of the
    /// watcher's temporary solution, and returns what differs, without values.
    /// </summary>
    /// <remarks>
    /// The SDK, the projects, and each project's references, imports, outputs, target frameworks, capabilities, issues,
    /// and evaluations are compared, with the reported properties of each evaluation compared to those of the other
    /// graph's evaluation in the same build context. <c>MSBuildStartupDirectory</c> is expected to differ between builds
    /// that start in different directories and is ignored; what is derived from it is not.
    /// </remarks>
    public static DotnetWatchGraphComparison Compare(DotnetWatchProjectGraphResult expected, DotnetWatchProjectGraphResult actual)
    {
        var differences = new List<string>();
        if (!PathComparer.Equals(expected.SdkDirectory, actual.SdkDirectory) || expected.SdkVersion != actual.SdkVersion)
        {
            differences.Add($"The SDK differs: '{expected.SdkDirectory}' and '{actual.SdkDirectory}'.");
        }

        if (!PathComparer.Equals(expected.DotnetExecutablePath, actual.DotnetExecutablePath))
        {
            differences.Add($"The dotnet executable differs: '{expected.DotnetExecutablePath}' and '{actual.DotnetExecutablePath}'.");
        }

        foreach (var path in expected.Projects.Keys.Where(path => !actual.Projects.ContainsKey(path)))
        {
            differences.Add($"Only the first graph has the project '{path}'.");
        }

        foreach (var path in actual.Projects.Keys.Where(path => !expected.Projects.ContainsKey(path)))
        {
            differences.Add($"Only the second graph has the project '{path}'.");
        }

        foreach (var (path, left) in expected.Projects)
        {
            if (!actual.Projects.TryGetValue(path, out var right))
            {
                continue;
            }

            AddIfDifferent(differences, path, "references", left.References, right.References, PathComparer);
            AddIfDifferent(differences, path, "imports", left.Imports, right.Imports, PathComparer);
            AddIfDifferent(differences, path, "outputs", left.Outputs, right.Outputs, PathComparer);
            AddIfDifferent(differences, path, "target frameworks", left.TargetFrameworks, right.TargetFrameworks, StringComparer.OrdinalIgnoreCase);
            AddIfDifferent(differences, path, "capabilities", left.Capabilities, right.Capabilities, StringComparer.OrdinalIgnoreCase);
            if (!left.Issues.ToHashSet().SetEquals(right.Issues))
            {
                differences.Add($"The issues of '{path}' differ.");
            }

            if (left.Evaluations.Count != right.Evaluations.Count ||
                left.Evaluations.Any(evaluation => !right.Evaluations.Any(evaluation.HasSameContext)))
            {
                differences.Add($"The evaluations of '{path}' differ.");
            }

            foreach (var evaluation in left.Evaluations)
            {
                if (right.Evaluations.FirstOrDefault(evaluation.HasSameContext) is not { } other)
                {
                    continue;
                }

                foreach (var name in evaluation.Properties.Keys.Union(other.Properties.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (!name.Equals("MSBuildStartupDirectory", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(evaluation.Properties.GetValueOrDefault(name), other.Properties.GetValueOrDefault(name), StringComparison.Ordinal))
                    {
                        differences.Add($"The property '{name}' of '{path}' differs{DescribeContext(evaluation)}.");
                    }
                }
            }
        }

        return new(differences.Count > MaxReportedDifferences ? [.. differences.Take(MaxReportedDifferences)] : differences);

        static void AddIfDifferent(List<string> differences, string path, string what, IReadOnlyList<string> left, IReadOnlyList<string> right, StringComparer comparer)
        {
            if (!left.ToHashSet(comparer).SetEquals(right))
            {
                differences.Add($"The {what} of '{path}' differ.");
            }
        }

        // Names the build context of an evaluation, for example " in its net8.0 evaluation"; nothing for the context of a
        // project that is evaluated once, without a selected framework or runtime global properties.
        static string DescribeContext(DotnetWatchProjectEvaluation evaluation) =>
            (evaluation.SelectedTargetFramework, evaluation.HasRuntimeGlobalProperties) switch
            {
                ({ Length: 0 }, false) => string.Empty,
                ({ Length: 0 }, true) => " in its evaluation with the request's runtime properties",
                (var framework, false) => $" in its {framework} evaluation",
                (var framework, true) => $" in its {framework} evaluation with the request's runtime properties",
            };
    }

    /// <summary>
    /// Returns why the watcher's build of <paramref name="root"/> can differ from Aspire's ordinary Debug build of it,
    /// without values.
    /// </summary>
    /// <remarks>
    /// The watcher gets no configuration and, for a file-based app, only <see cref="FileBasedAppAdaptationPropertyNames"/>,
    /// so each project builds with the values that its own files give it. Every evaluation in the closure of the root must
    /// therefore end with the Debug configuration, in that casing, and, when the watcher builds several projects through
    /// a temporary solution (which passes <c>Platform=AnyCPU</c> to each), with that platform. A file-based root must keep
    /// its hot reload prerequisites on, and no project may give a reference other global properties, because the build
    /// context and the outputs of that reference are unknown, or add references in a target, because the projects that
    /// the build builds are then unknown. Only final values are checked: a project that assigns another configuration and
    /// later restores Debug passes, although what its files derive in between differs from the ordinary build.
    /// A project without evaluations, for example one that was not found or failed to evaluate, has nothing to check and
    /// adds no problem, so an empty result is conclusive only when no project in the closure has an issue that says so;
    /// callers check <see cref="DotnetWatchProjectNode.Issues"/> first.
    /// </remarks>
    /// <param name="graph">A graph evaluated in the <see cref="DotnetWatchEvaluationContext.Watcher"/> context, with the
    /// watcher's environment.</param>
    /// <param name="root">A root of <paramref name="graph"/>.</param>
    /// <param name="requireAnyCpuPlatform">Whether the watcher builds the root through its temporary solution, as it builds
    /// the project files of a group that has several; file-based apps build on their own.</param>
    public static IReadOnlyList<DotnetWatchBuildContextProblem> FindBuildContextProblems(
        DotnetWatchProjectGraphResult graph,
        string root,
        bool requireAnyCpuPlatform)
    {
        var rootPath = Normalize(root);
        var problems = new List<DotnetWatchBuildContextProblem>();
        foreach (var path in GetClosure(graph, rootPath))
        {
            var node = graph.Projects[path];
            var isFileBasedRoot = PathComparer.Equals(path, rootPath) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            foreach (var evaluation in node.Evaluations)
            {
                // Output folders keep the configuration's casing (bin/$(Configuration)/ and obj/$(Configuration)/,
                // https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.DefaultOutputPaths.targets#L104-L113),
                // so on a case-sensitive file system a project that ends with "debug" builds into other folders than
                // Aspire's `--configuration Debug` builds, although MSBuild's conditions treat both alike. The platform and
                // the prerequisites compare case-insensitively: AnyCPU never appears in output paths
                // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.DefaultOutputPaths.targets#L26-L28),
                // and the SDK reads the prerequisites as booleans.
                if (!string.Equals(evaluation.Properties.GetValueOrDefault("Configuration"), "Debug", StringComparison.Ordinal))
                {
                    Add(new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, path, "Configuration"));
                }

                if (requireAnyCpuPlatform && !string.Equals(evaluation.Properties.GetValueOrDefault("Platform"), "AnyCPU", StringComparison.OrdinalIgnoreCase))
                {
                    Add(new(DotnetWatchBuildContextProblemKind.PlatformNotAnyCpu, path, "Platform"));
                }

                if (isFileBasedRoot)
                {
                    foreach (var name in FileBasedAppAdaptationPropertyNames)
                    {
                        if (!string.Equals(evaluation.Properties.GetValueOrDefault(name), "true", StringComparison.OrdinalIgnoreCase))
                        {
                            Add(new(DotnetWatchBuildContextProblemKind.HotReloadPrerequisiteOff, path, name));
                        }
                    }
                }
            }

            foreach (var issue in node.Issues)
            {
                DotnetWatchBuildContextProblemKind? kind = issue.Kind switch
                {
                    DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties => DotnetWatchBuildContextProblemKind.ReferenceChangesGlobalProperties,
                    DotnetWatchProjectIssueKind.TargetAddsReferences => DotnetWatchBuildContextProblemKind.TargetAddsReferences,
                    _ => null,
                };

                if (kind is { } problemKind)
                {
                    Add(new(problemKind, path, issue.Name ?? string.Empty, issue.File, issue.Line, issue.Column));
                }
            }
        }

        return problems;

        // A project with several evaluations, such as a multi-targeted one, reports each problem once.
        void Add(DotnetWatchBuildContextProblem problem)
        {
            if (!problems.Contains(problem))
            {
                problems.Add(problem);
            }
        }
    }

    /// <summary>
    /// Checks the adapter's output against the request and returns it as a graph with normalized paths, imports resolved
    /// from the output's import table, and reference cycles reported as issues.
    /// </summary>
    /// <exception cref="DotnetWatchEvaluationException">The output is not a complete graph of the roots.</exception>
    internal static DotnetWatchProjectGraphResult NormalizeGraph(
        DotnetWatchEvaluationOutput output,
        IReadOnlyList<string> roots,
        DotnetWatchSdkSelection sdk)
    {
        if (output.Projects is not { Count: > 0 } nodes || output.Sdk is null)
        {
            throw InvalidResponse("The evaluation adapter returned no projects.");
        }

        if (nodes.Count > DotnetWatchProjectEvaluationProtocol.MaxProjects)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluated graph has more than {DotnetWatchProjectEvaluationProtocol.MaxProjects} projects.");
        }

        // The adapter reports the folder from which MSBuild actually loaded, which must be the queried SDK's.
        if (!PathComparer.Equals(Normalize(output.Sdk.Directory), Normalize(sdk.Directory)))
        {
            throw InvalidResponse($"The evaluation adapter ran on the MSBuild in '{output.Sdk.Directory}' instead of the selected SDK '{sdk.Directory}'.");
        }

        var imports = NormalizeImports(output.Imports ?? []);

        // Projects share references, so each distinct reference or output path is normalized once as well.
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var projects = new Dictionary<string, DotnetWatchProjectNode>(PathComparer);
        foreach (var node in nodes)
        {
            if (string.IsNullOrEmpty(node?.Path) || !Path.IsPathFullyQualified(node.Path))
            {
                throw InvalidResponse("The evaluation adapter returned a project without a full path.");
            }

            var path = Normalize(node.Path);
            var directory = Path.GetDirectoryName(path)!;

            // The adapter resolves outputs against the directory that MSBuild builds the project in, which the physical
            // path does not give when the project file itself is a symbolic link.
            if (node.Outputs?.Any(static output => !string.IsNullOrWhiteSpace(output) && !Path.IsPathFullyQualified(output)) is true)
            {
                throw InvalidResponse($"The evaluation adapter returned an output of '{path}' that is not a full path.");
            }

            var result = new DotnetWatchProjectNode
            {
                Path = path,
                Evaluations = NormalizeEvaluations(node.Evaluations, path),
                References = NormalizeAll(node.References, directory),
                Imports = ResolveImports(node.ImportIndices ?? [], imports, path),
                Outputs = NormalizeAll(node.Outputs, directory),
                Capabilities = node.Capabilities ?? [],
                TargetFrameworks = node.TargetFrameworks ?? [],
                Issues = node.Issues ?? [],
            };
            if (!projects.TryAdd(path, result))
            {
                throw InvalidResponse($"The evaluation adapter returned the project '{path}' twice.");
            }
        }

        // The roots are the paths that the build uses; the graph identifies them, like every project, physically.
        IReadOnlyList<string> rootIdentities = [.. roots.Select(Normalize)];
        if (rootIdentities.FirstOrDefault(root => !projects.ContainsKey(root)) is { } missingRoot)
        {
            throw InvalidResponse($"The evaluation adapter did not return the root '{missingRoot}'.");
        }

        if (projects.Values.SelectMany(static project => project.References).FirstOrDefault(reference => !projects.ContainsKey(reference)) is { } missingReference)
        {
            throw InvalidResponse($"The evaluation adapter did not return the referenced project '{missingReference}'.");
        }

        foreach (var path in FindCycles(projects))
        {
            projects[path] = projects[path] with
            {
                Issues = [.. projects[path].Issues, new(DotnetWatchProjectIssueKind.ReferenceCycle, File: path)],
            };
        }

        return new(Normalize(sdk.Directory), Normalize(sdk.DotnetExecutablePath), sdk.Version, rootIdentities, projects);

        IReadOnlyList<string> NormalizeAll(IReadOnlyList<string>? paths, string directory)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            foreach (var path in paths ?? [])
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var key = Path.IsPathFullyQualified(path) ? path : directory + '\0' + path;
                if (!normalized.TryGetValue(key, out var full))
                {
                    try
                    {
                        full = NormalizeRelative(path, directory);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw InvalidResponse($"The evaluation adapter returned an invalid path for '{directory}'.");
                    }

                    normalized[key] = full;
                }

                if (seen.Add(full))
                {
                    result.Add(full);
                }
            }

            return result;
        }
    }

    // Each file of the table is normalized once: the projects of a graph share most imports (the SDK's files).
    private static string[] NormalizeImports(IReadOnlyList<string> imports)
    {
        if (imports.Count > DotnetWatchProjectEvaluationProtocol.MaxImports)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluated graph reads more than {DotnetWatchProjectEvaluationProtocol.MaxImports} files.");
        }

        var normalized = new string[imports.Count];
        for (var index = 0; index < imports.Count; index++)
        {
            if (string.IsNullOrEmpty(imports[index]) || !Path.IsPathFullyQualified(imports[index]))
            {
                throw InvalidResponse("The evaluation adapter returned an import that is not a full path.");
            }

            try
            {
                normalized[index] = Normalize(imports[index]);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw InvalidResponse("The evaluation adapter returned an import that is not a valid path.");
            }
        }

        return normalized;
    }

    // Property names compare case-insensitively, as in MSBuild. Each build context has at most one evaluation, so that
    // Compare can match evaluations by context.
    private static List<DotnetWatchProjectEvaluation> NormalizeEvaluations(IReadOnlyList<DotnetWatchProjectEvaluation?>? evaluations, string project)
    {
        var result = new List<DotnetWatchProjectEvaluation>();
        foreach (var evaluation in evaluations ?? [])
        {
            if (evaluation is null)
            {
                throw InvalidResponse($"The evaluation adapter returned an empty evaluation of '{project}'.");
            }

            var normalizedEvaluation = evaluation with
            {
                SelectedTargetFramework = evaluation.SelectedTargetFramework ?? string.Empty,
                Properties = new Dictionary<string, string>(evaluation.Properties ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase),
            };
            if (result.Any(normalizedEvaluation.HasSameContext))
            {
                throw InvalidResponse($"The evaluation adapter returned two evaluations of '{project}' in one build context.");
            }

            result.Add(normalizedEvaluation);
        }

        return result;
    }

    // Two entries of the table can normalize to one path (for example through a symbolic link), so each node lists a
    // path once.
    private static List<string> ResolveImports(IReadOnlyList<int> indices, string[] imports, string project)
    {
        var result = new List<string>(indices.Count);
        var seen = new HashSet<string>(PathComparer);
        foreach (var index in indices)
        {
            if ((uint)index >= (uint)imports.Length)
            {
                throw InvalidResponse($"The evaluation adapter returned an import position of '{project}' that is not in its import table.");
            }

            if (seen.Add(imports[index]))
            {
                result.Add(imports[index]);
            }
        }

        return result;
    }

    // Tarjan's strongly connected components: a project is on a cycle when its component has another project, or when it
    // references itself.
    private static List<string> FindCycles(Dictionary<string, DotnetWatchProjectNode> projects)
    {
        var onCycle = new List<string>();
        var index = new Dictionary<string, int>(PathComparer);
        var lowLink = new Dictionary<string, int>(PathComparer);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(PathComparer);
        foreach (var path in projects.Keys)
        {
            if (!index.ContainsKey(path))
            {
                Visit(path);
            }
        }

        return onCycle;

        void Visit(string path)
        {
            index[path] = lowLink[path] = index.Count;
            stack.Push(path);
            onStack.Add(path);
            foreach (var reference in projects[path].References)
            {
                if (!index.TryGetValue(reference, out var referenceIndex))
                {
                    Visit(reference);
                    lowLink[path] = Math.Min(lowLink[path], lowLink[reference]);
                }
                else if (onStack.Contains(reference))
                {
                    lowLink[path] = Math.Min(lowLink[path], referenceIndex);
                }
            }

            if (lowLink[path] != index[path])
            {
                return;
            }

            var component = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            }
            while (!PathComparer.Equals(member, path));

            if (component.Count > 1 || projects[path].References.Contains(path, PathComparer))
            {
                onCycle.AddRange(component);
            }
        }
    }

    private static string ReplaceSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static DotnetWatchEvaluationException InvalidResponse(string message) =>
        new(DotnetWatchEvaluationFailureKind.InvalidResponse, message);
}

/// <summary>
/// What differs between two evaluated graphs, without values; empty when they are equivalent.
/// </summary>
internal sealed record DotnetWatchGraphComparison(IReadOnlyList<string> Differences)
{
    /// <summary>
    /// Gets whether the graphs are equivalent.
    /// </summary>
    public bool IsEquivalent => Differences.Count == 0;
}

/// <summary>
/// Kinds of <see cref="DotnetWatchBuildContextProblem"/>.
/// </summary>
internal enum DotnetWatchBuildContextProblemKind
{
    /// <summary>
    /// An evaluation ends with a configuration other than Debug, in that casing.
    /// </summary>
    ConfigurationNotDebug,

    /// <summary>
    /// An evaluation ends with a platform other than <c>AnyCPU</c>, which the watcher's temporary solution passes.
    /// </summary>
    PlatformNotAnyCpu,

    /// <summary>
    /// A file-based app ends with a hot reload prerequisite (<see cref="DotnetWatchProjectGraph.FileBasedAppAdaptationPropertyNames"/>)
    /// other than <c>true</c>, so the hot reload agent cannot load.
    /// </summary>
    HotReloadPrerequisiteOff,

    /// <summary>
    /// A project gives a reference other global properties or targets, so the reference's build context and outputs are
    /// unknown.
    /// </summary>
    ReferenceChangesGlobalProperties,

    /// <summary>
    /// A target of a project adds, or may add, references that evaluation cannot see, so the projects that the build
    /// builds, and their outputs, are unknown.
    /// </summary>
    TargetAddsReferences,
}

/// <summary>
/// A reason why the watcher's build of a project can differ from Aspire's ordinary build of it, without values.
/// </summary>
/// <param name="Kind">The kind of problem.</param>
/// <param name="Project">The project whose evaluation has the problem.</param>
/// <param name="Name">The property, the reference metadata or property that changes global properties, or the target that
/// adds or may add references.</param>
/// <param name="File">The file of the reference metadata, property, or target element, when known.</param>
/// <param name="Line">The line in <paramref name="File"/>, when known.</param>
/// <param name="Column">The column in <paramref name="File"/>, when known.</param>
internal sealed record DotnetWatchBuildContextProblem(
    DotnetWatchBuildContextProblemKind Kind,
    string Project,
    string Name,
    string? File = null,
    int? Line = null,
    int? Column = null);
