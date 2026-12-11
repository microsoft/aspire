// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of the experimental slice annotation.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// Provides methods for configuring named subsets of resources for local application runs.
/// </summary>
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public static class SliceExtensions
{
    /// <summary>
    /// Declares a named slice and optionally adds resources as explicit members.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The case-insensitive slice name.</param>
    /// <param name="members">Resources to add as explicit slice members.</param>
    /// <returns>A handle for configuring slice metadata.</returns>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "The handle overload is for C# only; polyglot hosts use string slice names.")]
    public static SliceHandle AddSlice(
        this IDistributedApplicationBuilder builder,
        string name,
        params IResourceBuilder<IResource>[] members)
    {
        ArgumentNullException.ThrowIfNull(builder);
        SliceAnnotation.ValidateName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(members);

        foreach (var resource in builder.Resources)
        {
            if (resource is SliceDefinitionResource existing &&
                StringComparer.OrdinalIgnoreCase.Equals(existing.Definition.Name, name))
            {
                throw new DistributedApplicationException($"A slice named '{name}' has already been declared.");
            }
        }

        var handle = new SliceHandle(name);
        foreach (var member in members)
        {
            ArgumentNullException.ThrowIfNull(member);
            member.WithSlices(handle);
        }

        var definition = new SliceDefinitionResource(handle);
        definition.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(definition)
            .ExcludeFromManifest()
            .WithAnnotation(new HiddenAnnotation(HiddenBehavior.Always));

        return handle;
    }

    /// <summary>
    /// Adds a resource to one or more slices.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="sliceNames">The case-insensitive slice names.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// Repeated calls add membership rather than replacing it. Select one slice with the <c>Aspire:Slice</c>
    /// configuration setting. Selecting a slice marks resources without that membership for explicit start,
    /// including ungrouped resources, unless they have an <see cref="ExcludeFromSliceSelectionAnnotation"/>.
    /// Structural children without their own memberships inherit their parent's memberships. Their own memberships
    /// override that default. Display relationships and references do not inherit membership or select dependencies.
    /// Valid slice names are inferred from membership unless explicitly defined in <c>Aspire:Slices</c>.
    /// Use the <c>Aspire__Slice</c> environment variable or <c>dotnet run -- Aspire:Slice=catalog</c>
    /// to select a slice. No selection preserves normal startup, and publishing is unaffected.
    /// Selection does not change lifecycle commands.
    /// Unselected resources can be started later from the dashboard or resource commands.
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// builder.AddContainer("cache", "redis").WithSlices("catalog", "basket");
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException">The builder, slice names array, or a slice name is null.</exception>
    /// <exception cref="ArgumentException">A slice name is invalid.</exception>
    [AspireExport]
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<T> WithSlices<T>(this IResourceBuilder<T> builder, params string[] sliceNames) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sliceNames);
        foreach (var name in sliceNames)
        {
            SliceAnnotation.ValidateName(name, nameof(sliceNames));
        }

        var annotations = sliceNames.Select(name => new SliceAnnotation(name)).ToArray();
        foreach (var annotation in annotations)
        {
            if (!builder.Resource.Annotations.OfType<SliceAnnotation>()
                .Any(existing => StringComparer.OrdinalIgnoreCase.Equals(existing.SliceName, annotation.SliceName)))
            {
                builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Append);
            }
        }

        return builder;
    }

    /// <summary>
    /// Adds a resource to one or more declared slices.
    /// </summary>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "The handle overload is for C# only; polyglot hosts use string slice names.")]
    public static IResourceBuilder<T> WithSlices<T>(this IResourceBuilder<T> builder, params SliceHandle[] slices) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(slices);
        return builder.WithSlices(slices.Select(slice =>
        {
            ArgumentNullException.ThrowIfNull(slice);
            return slice.Name;
        }).ToArray());
    }

    /// <summary>
    /// Declares a local resource reference that is optional during initial slice selection.
    /// </summary>
    /// <typeparam name="T">The dependent resource type.</typeparam>
    /// <typeparam name="TDependency">The dependency resource type.</typeparam>
    /// <param name="builder">The dependent resource builder.</param>
    /// <param name="dependency">The optional dependency resource builder.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// This declares a reference relationship for slice validation. It does not add a readiness wait or
    /// change behavior when no slice is selected. Use it only when the dependent resource can run without
    /// the dependency during initial startup.
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var frontend = builder.AddProject("frontend", "../Frontend/Frontend.csproj")
    ///     .WithSlices("frontend")
    ///     .WithOptionalSliceReference(metrics);
    /// </code>
    /// </example>
    [AspireExport]
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<T> WithOptionalSliceReference<T, TDependency>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<TDependency> dependency)
        where T : IResource
        where TDependency : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        builder.WithReferenceRelationship(dependency.Resource);
        return builder.WithAnnotation(new OptionalSliceDependencyAnnotation(dependency.Resource));
    }
}
