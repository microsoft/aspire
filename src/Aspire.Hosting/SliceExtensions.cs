// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of the experimental slice API.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Resources;

namespace Aspire.Hosting;

/// <summary>
/// Provides methods for configuring named subsets of resources for local application runs and scoped deployments.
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
    /// <remarks>
    /// <para>
    /// Slice names are unique ignoring case, and can't contain whitespace, <c>,</c>, or <c>;</c> because
    /// selections are lists such as <c>aspire run --slice "catalog basket"</c>. Add more members later with
    /// <c>WithSlices</c>. Children inherit their parent's slices.
    /// </para>
    /// <para>
    /// Members of a selected slice are eligible to start automatically. A child without its own lifetime, such
    /// as a database, still needs its parent to start. Other resources stay in the model and wait for an
    /// explicit start, except resources marked with <c>ExcludeFromSlices</c>, which keep their normal startup
    /// behavior.
    /// </para>
    /// </remarks>
    /// <example>
    /// Declare a slice and run only it with <c>aspire run --slice catalog</c>:
    /// <code lang="csharp">
    /// var catalog = builder.AddSlice("catalog")
    ///     .WithDisplayName("Catalog")
    ///     .WithDescription("Catalog API and its database");
    ///
    /// var db = builder.AddPostgres("postgres").WithSlices(catalog).AddDatabase("catalogdb");
    /// builder.AddProject&lt;Projects.Catalog&gt;("catalog-api")
    ///     .WithSlices(catalog)
    ///     .WithReference(db)
    ///     .WaitFor(db);
    /// </code>
    /// </example>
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
                throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceAlreadyDeclared, name));
            }
        }

        foreach (var member in members)
        {
            ArgumentNullException.ThrowIfNull(member);
            if (!ReferenceEquals(member.ApplicationBuilder.Resources, builder.Resources))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceMemberBelongsToAnotherApplication, member.Resource.Name), nameof(members));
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
    /// add membership. Select one or more slices with <c>aspire run --slice</c>, for example
    /// <c>aspire run --slice catalog basket</c>; the selection is the union of the named slices.
    /// No selection preserves normal startup. <c>aspire deploy --slice</c> scopes a deployment to the same
    /// members, but the <c>Aspire:Slice</c> configuration default never does. Publishing is unaffected.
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
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceHandleUndeclared, slice.Name), nameof(slices));
            }
        }

        foreach (var slice in slices)
        {
            if (!builder.Resource.Annotations.OfType<SliceMembershipAnnotation>().Any(annotation => ReferenceEquals(annotation.Slice, slice)))
            {
                builder.WithAnnotation(new SliceMembershipAnnotation(slice), ResourceAnnotationMutationBehavior.Append);
            }
        }

        return builder;
    }

    /// <summary>
    /// Keeps a resource's normal startup behavior when a slice is selected.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// Use this for support resources that every slice needs, such as shared infrastructure. A selected slice
    /// does not defer the resource even when it is not a member. Child resources inherit this the same way they
    /// inherit slice membership. This does not override
    /// <see cref="ResourceBuilderExtensions.WithExplicitStart{T}(IResourceBuilder{T})"/>; a resource that is
    /// explicitly started still waits for a manual start.
    /// </remarks>
    /// <ats-remarks>
    /// Use this for support resources that every slice needs, such as shared infrastructure. A selected slice
    /// does not defer the resource even when it is not a member. This does not override explicit start; a
    /// resource that is explicitly started still waits for a manual start.
    /// </ats-remarks>
    /// <example>
    /// <code lang="csharp">
    /// builder.AddContainer("otel-collector", "otel/opentelemetry-collector").ExcludeFromSlices();
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException">The builder is null.</exception>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<T> ExcludeFromSlices<T>(this IResourceBuilder<T> builder) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithAnnotation(new ExcludeFromSliceSelectionAnnotation(), ResourceAnnotationMutationBehavior.Replace);
    }
}
