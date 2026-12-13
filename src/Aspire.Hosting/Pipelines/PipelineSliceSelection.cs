// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Pipelines;

/// <summary>
/// Describes the resources and dependency policy for a scoped deployment.
/// </summary>
/// <remarks>
/// This selection comes from explicit deployment options, not the AppHost's default run slice.
/// Infrastructure dependencies can appear in the execution graph without belonging to the selection.
/// </remarks>
/// <example>
/// <code>
/// if (context.PipelineContext.SliceSelection is { } slice)
/// {
///     context.Logger.LogInformation("Deploying slices {Slices}", string.Join(", ", slice.Slices));
/// }
/// </code>
/// </example>
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class PipelineSliceSelection
{
    internal PipelineSliceSelection(IReadOnlyList<string> slices, IEnumerable<IResource> resources, bool allowDependencyChanges)
    {
        Slices = slices;
        Resources = resources.ToFrozenSet<IResource>(ReferenceEqualityComparer.Instance);
        AllowDependencyChanges = allowDependencyChanges;
    }

    /// <summary>
    /// Gets the selected slice names in selection order, without duplicates.
    /// </summary>
    public IReadOnlyList<string> Slices { get; }

    /// <summary>
    /// Gets the slice members and their deployment targets, excluding out-of-slice dependencies.
    /// </summary>
    public IReadOnlySet<IResource> Resources { get; }

    /// <summary>
    /// Gets whether infrastructure dependencies outside the slice can be changed.
    /// </summary>
    /// <remarks>
    /// This does not allow redeploying compute resources outside the slice.
    /// </remarks>
    public bool AllowDependencyChanges { get; }
}
