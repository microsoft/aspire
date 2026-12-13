// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

#pragma warning disable ASPIRESLICES001 // Handles are the experimental slice API.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents a declared named slice.
/// </summary>
[AspireExport(ExposeMethods = true)]
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class SliceHandle
{
    internal SliceHandle(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // Selections are lists separated by whitespace or commas, for example `--slice "catalog basket"`.
        if (name.Any(char.IsWhiteSpace) || name.Contains(',') || name.Contains(';'))
        {
            throw new ArgumentException("A slice name cannot contain whitespace, ',' or ';'.", nameof(name));
        }

        Name = name;
    }

    /// <summary>
    /// Gets the slice name.
    /// </summary>
    [AspireExport]
    public string Name { get; }

    /// <summary>
    /// Gets the stable identifier for the slice.
    /// </summary>
    public string Id => $"slice:{Name}";

    /// <summary>
    /// Gets the display name.
    /// </summary>
    public string? DisplayName { get; private set; }

    /// <summary>
    /// Gets the description.
    /// </summary>
    public string? Description { get; private set; }

    /// <summary>
    /// Sets the display name.
    /// </summary>
    /// <param name="displayName">The name shown in the Dashboard instead of <see cref="Name"/>.</param>
    /// <returns>This handle, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="displayName"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="displayName"/> is <see langword="null"/>.</exception>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public SliceHandle WithDisplayName(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        DisplayName = displayName;
        return this;
    }

    /// <summary>
    /// Sets the description.
    /// </summary>
    /// <param name="description">A short description shown with the slice in the Dashboard.</param>
    /// <returns>This handle, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="description"/> is <see langword="null"/>.</exception>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public SliceHandle WithDescription(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        Description = description;
        return this;
    }
}

internal sealed class SliceDefinitionResource(SliceHandle handle) : IResourceWithoutLifetime
{
    public string Name { get; } = $"__aspire_slice_{handle.Name}";
    public ResourceAnnotationCollection Annotations { get; } = new();
    public SliceHandle Definition { get; } = handle;
}

// Records a resource's direct slice membership. SliceHandle is the public configuration object and is
// intentionally not an annotation, so membership can only be added through WithSlices.
internal sealed class SliceMembershipAnnotation(SliceHandle slice) : IResourceAnnotation
{
    public SliceHandle Slice { get; } = slice;
}
