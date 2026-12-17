// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Accumulates what the evaluations of one physical project report, in the order in which they report it.
/// </summary>
internal sealed class ProjectNodeBuilder(string path)
{
    private readonly UniqueList<string> _references = new(ProjectGraphEvaluator.s_pathComparer);
    private readonly UniqueList<string> _imports = new(ProjectGraphEvaluator.s_pathComparer);
    private readonly UniqueList<string> _outputs = new(StringComparer.Ordinal);
    private readonly UniqueList<string> _capabilities = new(StringComparer.OrdinalIgnoreCase);
    private readonly UniqueList<string> _targetFrameworks = new(StringComparer.OrdinalIgnoreCase);
    private readonly UniqueList<DotnetWatchProjectIssue> _issues = new(EqualityComparer<DotnetWatchProjectIssue>.Default);
    private readonly List<DotnetWatchProjectEvaluation> _evaluations = [];
    private string? _buildPath;

    /// <summary>
    /// Records a path at which the project is built. MSBuild builds a project once per path, so a second path that
    /// resolves to the same file, such as one through a symbolic link, is reported.
    /// </summary>
    public void AddBuildPath(string buildPath)
    {
        if (_buildPath is null)
        {
            _buildPath = buildPath;
        }
        else if (!string.Equals(_buildPath, buildPath, StringComparison.OrdinalIgnoreCase))
        {
            _issues.Add(new(DotnetWatchProjectIssueKind.AliasedProject, Name: buildPath, File: _buildPath));
        }
    }

    /// <summary>
    /// Records the properties of an evaluation in its build context, unless the project already has an evaluation in that
    /// context, as when a reference that is RID-agnostic gets no runtime global properties from a project that has them.
    /// </summary>
    public void AddEvaluation(string selectedTargetFramework, bool hasRuntimeGlobalProperties, IReadOnlyDictionary<string, string> properties)
    {
        var evaluation = new DotnetWatchProjectEvaluation
        {
            SelectedTargetFramework = selectedTargetFramework,
            HasRuntimeGlobalProperties = hasRuntimeGlobalProperties,
            Properties = properties,
        };
        if (!_evaluations.Any(evaluation.HasSameContext))
        {
            _evaluations.Add(evaluation);
        }
    }

    public void AddReference(string reference) => _references.Add(reference);

    public void AddImport(string import)
    {
        if (!string.IsNullOrEmpty(import))
        {
            _imports.Add(import);
        }
    }

    /// <summary>
    /// Records a folder or file that a build of the project writes, as a full path. MSBuild resolves a relative output
    /// against the directory of the path that it builds the project at, which is not the physical project's directory
    /// when the project file itself is a symbolic link.
    /// </summary>
    public void AddOutput(string projectDirectory, string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        try
        {
            _outputs.Add(Path.GetFullPath(output.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), projectDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // The client rejects an output that is not a full path, as it rejects one that is not a valid path.
            _outputs.Add(output);
        }
    }

    public void AddCapability(string capability)
    {
        if (DotnetWatchProjectEvaluationProtocol.CapabilityNames.FirstOrDefault(name => name.Equals(capability, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            _capabilities.Add(known);
        }
    }

    public void AddTargetFramework(string targetFramework) => _targetFrameworks.Add(targetFramework);

    public void AddIssue(DotnetWatchProjectIssue issue) => _issues.Add(issue);

    /// <summary>
    /// Returns what the evaluations reported, with the imports as positions in <paramref name="imports"/>.
    /// </summary>
    public DotnetWatchEvaluatedProject Build(ImportTable imports)
    {
        // A project that no evaluation could read has no outputs, and the issue that says why is enough.
        if (_outputs.Count == 0 && _evaluations.Count > 0)
        {
            _issues.Add(new(DotnetWatchProjectIssueKind.NoOutputs, File: path));
        }

        return new()
        {
            Path = path,
            Evaluations = [.. _evaluations],
            References = _references.ToList(),
            ImportIndices = [.. _imports.ToList().Select(imports.GetIndex)],
            Outputs = _outputs.ToList(),
            Capabilities = _capabilities.ToList(),
            TargetFrameworks = _targetFrameworks.ToList(),
            Issues = _issues.ToList(),
        };
    }

    private sealed class UniqueList<T>(IEqualityComparer<T> comparer)
    {
        private readonly List<T> _items = [];
        private readonly HashSet<T> _seen = new(comparer);

        public int Count => _items.Count;

        public void Add(T item)
        {
            if (_seen.Add(item))
            {
                _items.Add(item);
            }
        }

        public List<T> ToList() => [.. _items];
    }
}
