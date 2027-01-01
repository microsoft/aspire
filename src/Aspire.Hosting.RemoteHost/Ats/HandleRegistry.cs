// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aspire.TypeSystem;
using Microsoft.Extensions.Hosting;

namespace Aspire.Hosting.RemoteHost.Ats;

/// <summary>
/// Manages registration and lookup of ATS handles for capability dispatch.
/// Handles are opaque references with unguessable IDs and separately recorded ATS types.
/// </summary>
internal sealed class HandleRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, HandleEntry> _handles = new();
    private readonly object _hostShutdownGate = new();
    private Task? _hostShutdown;
    private List<Exception>? _hostShutdownFailures;
    // The hosts that the registry shut down, and the ones among them that their shutdown disposed: a DistributedApplication
    // shuts down when it's disposed. Only one shutdown writes them at a time: the one that ShutDownHostsAsync runs, then
    // DisposeAsync's, once that one completed.
    private readonly HashSet<object> _shutDownHosts = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _hostsDisposedByShutdown = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Registers an object as a handle with the specified ATS type ID.
    /// </summary>
    /// <param name="obj">The object to register.</param>
    /// <param name="typeId">The ATS type ID (e.g., "aspire.redis/RedisBuilder").</param>
    /// <returns>The opaque handle ID.</returns>
    public string Register(object obj, string typeId)
    {
        var entry = new HandleEntry
        {
            Object = obj,
            TypeId = typeId
        };
        string handleId;
        do
        {
            // Handles can be relayed across connections. Possession delegates access,
            // so use 128 bits of cryptographic randomness instead of enumerable IDs.
            handleId = RandomNumberGenerator.GetHexString(32, lowercase: true);
        }
        while (!_handles.TryAdd(handleId, entry));

        return handleId;
    }

    /// <summary>
    /// Tries to get a handle entry by its ID.
    /// </summary>
    /// <param name="handleId">The handle ID.</param>
    /// <param name="obj">The underlying object if found.</param>
    /// <param name="typeId">The ATS type ID if found.</param>
    /// <returns>True if the handle was found, false otherwise.</returns>
    public bool TryGet(string handleId, out object? obj, out string? typeId)
    {
        if (_handles.TryGetValue(handleId, out var entry))
        {
            obj = entry.Object;
            typeId = entry.TypeId;
            return true;
        }

        obj = null;
        typeId = null;
        return false;
    }

    /// <summary>
    /// Gets the underlying object for a handle.
    /// </summary>
    /// <param name="handleId">The handle ID.</param>
    /// <returns>The underlying object.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the handle is not found.</exception>
    public object GetObject(string handleId)
    {
        if (!_handles.TryGetValue(handleId, out var entry))
        {
            throw new InvalidOperationException($"Handle '{handleId}' not found in registry");
        }
        return entry.Object;
    }

    /// <summary>
    /// Gets the underlying object for a handle, cast to the specified type.
    /// </summary>
    /// <typeparam name="T">The expected type.</typeparam>
    /// <param name="handleId">The handle ID.</param>
    /// <returns>The underlying object.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the handle is not found or type doesn't match.</exception>
    public T GetObject<T>(string handleId) where T : class
    {
        var obj = GetObject(handleId);
        if (obj is not T typed)
        {
            throw new InvalidOperationException(
                $"Handle '{handleId}' contains {obj.GetType().FullName}, expected {typeof(T).FullName}");
        }
        return typed;
    }

    /// <summary>
    /// Gets the ATS type ID for a handle.
    /// </summary>
    /// <param name="handleId">The handle ID.</param>
    /// <returns>The ATS type ID.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the handle is not found.</exception>
    public string GetTypeId(string handleId)
    {
        if (!_handles.TryGetValue(handleId, out var entry))
        {
            throw new InvalidOperationException($"Handle '{handleId}' not found in registry");
        }
        return entry.TypeId;
    }

    /// <summary>
    /// Checks if a handle exists in the registry.
    /// </summary>
    /// <param name="handleId">The handle ID.</param>
    /// <returns>True if the handle exists, false otherwise.</returns>
    public bool Contains(string handleId)
    {
        return _handles.ContainsKey(handleId);
    }

    /// <summary>
    /// Unregisters a handle from the registry.
    /// </summary>
    /// <param name="handleId">The handle ID to unregister.</param>
    /// <returns>True if the handle was removed, false if it wasn't found.</returns>
    public bool Unregister(string handleId)
    {
        return _handles.TryRemove(handleId, out _);
    }

    /// <summary>
    /// Marshals an object to a JSON handle reference.
    /// </summary>
    /// <param name="obj">The object to marshal.</param>
    /// <param name="typeId">The ATS type ID.</param>
    /// <returns>A JsonObject containing the handle reference.</returns>
    public JsonObject Marshal(object obj, string typeId)
    {
        var handleId = Register(obj, typeId);
        return new JsonObject
        {
            ["$handle"] = handleId,
            ["$type"] = typeId
        };
    }

    /// <summary>
    /// Gets the count of registered handles.
    /// </summary>
    public int Count => _handles.Count;

    /// <summary>
    /// Shuts down the hosts that the registry holds, without disposing its other objects.
    /// </summary>
    /// <remarks>
    /// The shutdown runs once, and later calls return its task. A <c>DistributedApplication</c> is shut down by disposing
    /// it, and other hosts are stopped. The hosts shut down concurrently, so one that's slow to stop doesn't delay the
    /// others. <see cref="DisposeAsync"/> waits for this shutdown, and starts it if no one did, then shuts down the hosts
    /// that were registered after it started, and disposes the registry's other objects.
    /// </remarks>
    /// <returns>A task that completes when the hosts are shut down, and that faults with the failures of their shutdown.</returns>
    public Task ShutDownHostsAsync()
    {
        lock (_hostShutdownGate)
        {
            // Run the hosts' shutdown code on the thread pool, rather than under the lock.
            return _hostShutdown ??= Task.Run(async () =>
            {
                _hostShutdownFailures = await ShutDownHostsCoreAsync(GetObjects()).ConfigureAwait(false);
                ThrowIfFailed(_hostShutdownFailures);
            });
        }
    }

    /// <summary>
    /// Shuts down owned hosts, disposes registered objects, and clears the registry.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // Shut down owned hosts before disposing any other handle, so that their shutdown work runs while the services
        // and DCP that it uses are still alive. A DistributedApplication shuts down when it's disposed: if the guest runs
        // it, its DisposeAsync asks the run to stop the application, which stops the host, and disposes the host after the
        // run returns. If the application doesn't stop within the host's shutdown timeout, for example because its
        // startup ignores the shutdown, DisposeAsync returns, and the host is disposed once the application has stopped.
        // Stopping it here as well would run its hosted services' shutdown twice, and concurrently. One that
        // was started without being run isn't stopped by its disposal, but guests can only run an application. Disposal
        // alone doesn't run the hosted services' shutdown of other hosts, so they're stopped here and disposed below. The
        // host's HostOptions shutdown timeout bounds its stop.
        var hostShutdown = ShutDownHostsAsync();
        await hostShutdown.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // The disposal reports the shutdown's failures with its own, below, and only once.
        _ = hostShutdown.Exception;
        var exceptions = Interlocked.Exchange(ref _hostShutdownFailures, null);

        var objects = GetObjects();
        _handles.Clear();
        // A host can be registered after the shutdown above took its snapshot of the registry.
        if (await ShutDownHostsCoreAsync(objects).ConfigureAwait(false) is { } lateFailures)
        {
            (exceptions ??= []).AddRange(lateFailures);
        }

        // An application whose shutdown outlasted its host's shutdown timeout still stops while these objects are
        // disposed, and they can include objects that it owns and that a guest holds handles to, such as its service
        // provider.
        foreach (var obj in objects)
        {
            if (_hostsDisposedByShutdown.Contains(obj))
            {
                continue;
            }

            try
            {
                if (obj is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else if (obj is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }

        // Still release the other owned objects after a stop/dispose failure, without
        // losing either failure or changing the exception for a single failing object.
        ThrowIfFailed(exceptions);
    }

    // An object can be registered under several handles; it's shut down and disposed once.
    private List<object> GetObjects()
        => _handles.Values.Select(entry => entry.Object).Distinct<object>(ReferenceEqualityComparer.Instance).ToList();

    // Shuts down the hosts among the objects that the registry hasn't shut down yet, and returns their failures.
    private async Task<List<Exception>?> ShutDownHostsCoreAsync(List<object> objects)
    {
        // Ask every host to shut down before waiting for any of them. The server bounds the shutdown by its own shutdown
        // timeout, and then stops the integration hosts: if one slow host held the others back, they'd only start to shut
        // down after the integration hosts that own their callbacks were gone. Each shutdown starts on the thread pool, so
        // a host whose stop blocks before it first yields doesn't hold back the others either. The bookkeeping sets are
        // only written here, before the shutdowns start.
        var shutdowns = new List<Task<Exception?>>();
        foreach (var host in objects.OfType<IHost>())
        {
            if (!_shutDownHosts.Add(host))
            {
                continue;
            }

            var disposes = IsDistributedApplication(host) && host is IAsyncDisposable;
            if (disposes)
            {
                _hostsDisposedByShutdown.Add(host);
            }

            shutdowns.Add(Task.Run(() => ShutDownHostAsync(host, disposes)));
        }

        List<Exception>? exceptions = null;
        foreach (var failure in await Task.WhenAll(shutdowns).ConfigureAwait(false))
        {
            if (failure is not null)
            {
                (exceptions ??= []).Add(failure);
            }
        }

        return exceptions;
    }

    // Returns the host's shutdown failure, rather than throwing it, so that a canceled shutdown counts as a failure too,
    // and the failures keep the registry's order.
    private static async Task<Exception?> ShutDownHostAsync(IHost host, bool disposes)
    {
        try
        {
            if (disposes)
            {
                await ((IAsyncDisposable)host).DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await host.StopAsync().ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void ThrowIfFailed(List<Exception>? exceptions)
    {
        if (exceptions is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }
        else if (exceptions is { Count: > 1 })
        {
            throw new AggregateException(exceptions);
        }
    }

    // Aspire.Hosting is loaded at run time from the app's packages, and isn't referenced here, so the application is
    // recognized by its type's name. That includes a subclass, such as the testing builder's application.
    private static bool IsDistributedApplication(object obj)
    {
        for (var type = obj.GetType(); type is not null; type = type.BaseType)
        {
            if (HostingTypeHelpers.IsDistributedApplicationType(type))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class HandleEntry
    {
        public required object Object { get; init; }
        public required string TypeId { get; init; }
    }
}

/// <summary>
/// Reference to an ATS handle. Used when passing handles as arguments.
/// JSON shape: { "$handle": "e69a6f159467fe4c9c2c8a2f170d6860", "$type": "Aspire.Hosting.Redis/..." }
/// </summary>
internal sealed class HandleRef
{
    /// <summary>
    /// The handle identifier.
    /// </summary>
    public required string HandleId { get; init; }

    /// <summary>
    /// Creates a HandleRef from a JSON node if it contains a $handle property.
    /// </summary>
    public static HandleRef? FromJsonNode(JsonNode? node)
    {
        if (node is JsonObject obj && obj.TryGetPropertyValue("$handle", out var handleNode))
        {
            var handleId = handleNode?.GetValue<string>();
            if (!string.IsNullOrEmpty(handleId))
            {
                return new HandleRef { HandleId = handleId };
            }
        }
        return null;
    }

    /// <summary>
    /// Checks if a JSON node is a handle reference.
    /// </summary>
    public static bool IsHandleRef(JsonNode? node)
    {
        return node is JsonObject obj && obj.ContainsKey("$handle");
    }
}
