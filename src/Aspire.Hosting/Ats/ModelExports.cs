// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Runtime.ExceptionServices;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Ats;

/// <summary>
/// ATS exports for distributed application model access.
/// </summary>
internal static class ModelExports
{
    /// <summary>
    /// Gets the distributed application model from the service provider.
    /// </summary>
    /// <param name="serviceProvider">The service provider handle.</param>
    /// <returns>The distributed application model handle.</returns>
    [AspireExport]
    public static DistributedApplicationModel GetDistributedApplicationModel(this IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        return serviceProvider.GetRequiredService<DistributedApplicationModel>();
    }

    /// <summary>
    /// Gets all resources in the distributed application model.
    /// </summary>
    /// <param name="model">The distributed application model handle.</param>
    /// <returns>The resources in the model.</returns>
    [AspireExport]
    public static IResource[] GetResources(this DistributedApplicationModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        return [.. model.Resources];
    }

    /// <summary>
    /// Finds a resource by name.
    /// </summary>
    /// <param name="model">The distributed application model handle.</param>
    /// <param name="name">The resource name.</param>
    /// <returns>The matching resource, or <see langword="null"/> when not found.</returns>
    [AspireExport]
    public static IResource? FindResourceByName(this DistributedApplicationModel model, string name)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return model.Resources.SingleOrDefault(resource => StringComparers.ResourceName.Equals(resource.Name, name));
    }

    /// <summary>
    /// Gets all resources added to the application so far.
    /// </summary>
    /// <param name="builder">The distributed application builder handle.</param>
    /// <returns>The resources added to the builder, including those an integration added.</returns>
    /// <remarks>
    /// Mirrors <c>builder.Resources</c> in a C# AppHost. Each resource is typed as its own type, or as its nearest
    /// exported base type, so it can be converted to that type.
    /// </remarks>
    [AspireExport(MethodName = "getResources")]
    public static IResource[] GetBuilderResources(this IDistributedApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return [.. builder.Resources];
    }

    /// <summary>
    /// Creates a resource builder for a resource of the application.
    /// </summary>
    /// <param name="builder">The distributed application builder handle.</param>
    /// <param name="resource">The resource, such as one returned by <c>getResources</c> or <c>findResourceByName</c>.</param>
    /// <returns>A builder for the resource, typed as the resource's own type.</returns>
    /// <remarks>
    /// Mirrors <c>builder.CreateResourceBuilder(resource)</c> in a C# AppHost. The builder is created for the resource's
    /// own type and typed as that type, or as its nearest exported base type, so it can be converted to that type and
    /// configured with its methods.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<IResource> CreateResourceBuilder(this IDistributedApplicationBuilder builder, IResource resource)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            return (IResourceBuilder<IResource>)s_createResourceBuilder
                .MakeGenericMethod(resource.GetType())
                .Invoke(builder, [resource])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static readonly MethodInfo s_createResourceBuilder =
        typeof(IDistributedApplicationBuilder).GetMethod(nameof(IDistributedApplicationBuilder.CreateResourceBuilder))!;
}
