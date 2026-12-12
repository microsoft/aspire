// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

#pragma warning disable ASPIRESLICES001 // Handles are the experimental slice API.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents a declared named slice.
/// </summary>
[AspireExport(ExposeProperties = true, ExposeMethods = true)]
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class SliceHandle : IResourceAnnotation
{
    internal SliceHandle(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name != name.Trim() || name.Contains(',') || name.Contains(';'))
        {
            throw new ArgumentException("A slice name cannot have surrounding whitespace or contain ',' or ';'.", nameof(name));
        }

        Name = name;
    }

    /// <summary>
    /// Gets the slice name.
    /// </summary>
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
    /// Gets the tags associated with the slice.
    /// </summary>
    public IReadOnlyList<string> Tags { get; private set; } = [];

    /// <summary>
    /// Sets the display name.
    /// </summary>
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
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public SliceHandle WithDescription(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        Description = description;
        return this;
    }

    /// <summary>
    /// Sets the tags associated with the slice.
    /// </summary>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public SliceHandle WithTags(params string[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        Tags = tags
            .Select(tag =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(tag);
                return tag.Trim();
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return this;
    }
}

internal sealed class SliceDefinitionResource(SliceHandle handle) : IResourceWithoutLifetime
{
    public string Name { get; } = $"__aspire_slice_{handle.Name}";
    public ResourceAnnotationCollection Annotations { get; } = new();
    public SliceHandle Definition { get; } = handle;
}
