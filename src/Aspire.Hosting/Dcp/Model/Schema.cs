// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dcp.Model;

internal sealed class Schema
{
    private readonly Dictionary<Type, ResourceMetadata> _byType = new();

    public void Add<T>(string kind, string resource) where T : CustomResource
    {
        Add<T>(Dcp.GroupVersion, kind, resource, ResourceScope.OptionalNamespace);
    }

    public void Add<T>(GroupVersion groupVersion, string kind, string resource, ResourceScope scope) where T : CustomResource
    {
        _byType.Add(typeof(T), new(groupVersion, kind, resource, scope));
    }

    public bool TryGet<T>(out ResourceMetadata metadata) where T : CustomResource
        => _byType.TryGetValue(typeof(T), out metadata);
}

internal enum ResourceScope
{
    // DCP serves V1 kinds cluster-scoped, but the client has always routed to the namespaced path when a
    // caller supplies a namespace. Keep passing the caller's namespace through unchanged for those kinds.
    OptionalNamespace,
    Cluster,
    Namespaced,
}

internal readonly record struct ResourceMetadata(GroupVersion GroupVersion, string Kind, string Resource, ResourceScope Scope)
{
    /// <summary>
    /// Resolves the namespace for an operation on a single named object (create, get, patch, delete, logs).
    /// </summary>
    public string? GetObjectNamespace(string? namespaceParameter)
    {
        // Without a namespace these requests would go to the cluster-scoped path, which a namespaced kind
        // does not serve; the resulting 404 would be indistinguishable from the object not existing.
        if (Scope is ResourceScope.Namespaced && string.IsNullOrEmpty(namespaceParameter))
        {
            throw new ArgumentException($"Resource kind '{Kind}' is namespaced and requires a namespace.", nameof(namespaceParameter));
        }

        return GetCollectionNamespace(namespaceParameter);
    }

    /// <summary>
    /// Resolves the namespace for a list or watch. Namespaced kinds may omit it to span all namespaces.
    /// </summary>
    public string? GetCollectionNamespace(string? namespaceParameter)
    {
        if (Scope is ResourceScope.Cluster)
        {
            if (!string.IsNullOrEmpty(namespaceParameter))
            {
                throw new ArgumentException($"Resource kind '{Kind}' is cluster-scoped.", nameof(namespaceParameter));
            }

            return null;
        }

        return namespaceParameter;
    }
}
