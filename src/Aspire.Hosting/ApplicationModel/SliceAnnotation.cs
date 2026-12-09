// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Associates a resource with a named slice for local application runs.
/// </summary>
/// <param name="sliceName">The slice name. Names are compared case-insensitively.</param>
/// <remarks>
/// A resource can have multiple slice annotations. Use <c>WithSlices</c> to configure membership.
/// </remarks>
/// <exception cref="ArgumentNullException"><paramref name="sliceName"/> is null.</exception>
/// <exception cref="ArgumentException">
/// <paramref name="sliceName"/> is empty, contains only whitespace, has surrounding whitespace, or contains ',' or ';'.
/// </exception>
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class SliceAnnotation(string sliceName) : IResourceAnnotation
{
    /// <summary>
    /// Gets the name of the slice.
    /// </summary>
    public string SliceName { get; } = ValidateName(sliceName, nameof(sliceName));

    internal static string ValidateName(string name, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
        if (name != name.Trim() || name.Contains(',') || name.Contains(';'))
        {
            throw new ArgumentException("A slice name cannot have surrounding whitespace or contain ',' or ';'.", paramName);
        }

        return name;
    }
}

/// <summary>
/// Marks a declared dependency as optional for initial slice validation.
/// </summary>
internal sealed class OptionalSliceDependencyAnnotation(IResource resource) : IResourceAnnotation
{
    public IResource Resource { get; } = resource;
}
