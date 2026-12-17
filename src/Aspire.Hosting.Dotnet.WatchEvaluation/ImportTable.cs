// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// The files that the evaluations of a graph read, each once, in the order in which the projects first report them
/// (<see cref="DotnetWatchEvaluationOutput.Imports"/>).
/// </summary>
internal sealed class ImportTable
{
    private readonly Dictionary<string, int> _indices = new(ProjectGraphEvaluator.s_pathComparer);
    private readonly List<string> _paths = [];

    /// <summary>
    /// Gets the files by position.
    /// </summary>
    public IReadOnlyList<string> Paths => _paths;

    /// <summary>
    /// Returns the position of <paramref name="path"/>, which is added when it is new.
    /// </summary>
    /// <exception cref="ProtocolLimitException">The table would exceed
    /// <see cref="DotnetWatchProjectEvaluationProtocol.MaxImports"/>.</exception>
    public int GetIndex(string path)
    {
        if (!_indices.TryGetValue(path, out var index))
        {
            if (_paths.Count >= DotnetWatchProjectEvaluationProtocol.MaxImports)
            {
                throw new ProtocolLimitException(DotnetWatchEvaluationOutputErrorKind.TooManyImports);
            }

            index = _paths.Count;
            _paths.Add(path);
            _indices.Add(path, index);
        }

        return index;
    }
}
