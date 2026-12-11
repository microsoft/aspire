// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of the experimental slice API.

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
    /// <exception cref="ArgumentNullException">The builder, name, or members are null.</exception>
    /// <exception cref="ArgumentException">The name is invalid or a member belongs to another application.</exception>
    /// <exception cref="DistributedApplicationException">A slice with this name is already declared.</exception>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Polyglot hosts add members using WithSlices.")]
    public static SliceHandle AddSlice(
        this IDistributedApplicationBuilder builder,
        string name,
        params IResourceBuilder<IResource>[] members)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(members);
        var handle = new SliceHandle(name);

        foreach (var resource in builder.Resources)
        {
            if (resource is SliceDefinitionResource existing &&
                StringComparer.OrdinalIgnoreCase.Equals(existing.Definition.Name, name))
            {
                throw new DistributedApplicationException($"A slice named '{name}' has already been declared.");
            }
        }

        foreach (var member in members)
        {
            ArgumentNullException.ThrowIfNull(member);
            if (!ReferenceEquals(member.ApplicationBuilder.Resources, builder.Resources))
            {
                throw new ArgumentException($"Resource '{member.Resource.Name}' belongs to another application.", nameof(members));
            }
        }

        var definition = new SliceDefinitionResource(handle);
        definition.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(definition)
            .ExcludeFromManifest()
            .WithAnnotation(new HiddenAnnotation(HiddenBehavior.Always));

        foreach (var member in members)
        {
            member.WithSlices(handle);
        }

        return handle;
    }

    /// <summary>
    /// Declares a named slice for a polyglot AppHost.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The case-insensitive slice name.</param>
    /// <returns>A handle for configuring slice metadata and assigning members.</returns>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport("addSlice")]
    internal static SliceHandle AddSliceForPolyglot(
        this IDistributedApplicationBuilder builder,
        string name)
    {
        return builder.AddSlice(name);
    }

    /// <summary>
    /// Adds a resource to one or more declared slices.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="slices">The slice handles returned by <see cref="AddSlice"/>.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// Repeated calls add membership rather than replacing it. Children inherit membership through structural
    /// and display parent links; their own membership adds to what they inherit. References and waits do not
    /// add membership. Select a slice with <c>aspire run --slice</c> or a union with <c>aspire run --slice-tag</c>.
    /// No selection preserves normal startup, and publishing is unaffected.
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var catalog = builder.AddSlice("catalog");
    /// var basket = builder.AddSlice("basket");
    /// builder.AddContainer("cache", "redis").WithSlices(catalog, basket);
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException">The builder, slices array, or a slice handle is null.</exception>
    /// <exception cref="ArgumentException">A slice handle is not declared in the resource's application.</exception>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithSlices<T>(this IResourceBuilder<T> builder, params SliceHandle[] slices) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(slices);
        foreach (var slice in slices)
        {
            ArgumentNullException.ThrowIfNull(slice);
            if (!builder.ApplicationBuilder.Resources.OfType<SliceDefinitionResource>()
                .Any(definition => ReferenceEquals(definition.Definition, slice)))
            {
                throw new ArgumentException($"Slice '{slice.Name}' is not declared in this application.", nameof(slices));
            }
        }

        foreach (var slice in slices)
        {
            if (!builder.Resource.Annotations.OfType<SliceHandle>().Contains(slice))
            {
                builder.WithAnnotation(slice, ResourceAnnotationMutationBehavior.Append);
            }
        }

        return builder;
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
    /// var frontendSlice = builder.AddSlice("frontend");
    /// var frontend = builder.AddProject("frontend", "../Frontend/Frontend.csproj")
    ///     .WithSlices(frontendSlice)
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
