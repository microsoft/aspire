// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.TypeSystem;
using Aspire.Hosting.RemoteHost.Ats;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Aspire.Hosting.RemoteHost.Tests;

public class HandleRegistryTests
{
    [Fact]
    public void Register_ReturnsOpaqueRandomHandleId()
    {
        var registry = new HandleRegistry();
        var obj = new object();

        var handleId = registry.Register(obj, "aspire/TestType");

        Assert.Matches("^[0-9a-f]{32}$", handleId);
        Assert.Equal("aspire/TestType", registry.GetTypeId(handleId));
    }

    [Fact]
    public void Register_UsesIndependentIdentifiersAcrossRegistries()
    {
        var registry = new HandleRegistry();
        var otherRegistry = new HandleRegistry();

        var handle1 = registry.Register(new object(), "aspire/Test");
        var handle2 = registry.Register(new object(), "aspire/Test");
        var handle3 = otherRegistry.Register(new object(), "aspire/Test");

        Assert.Equal(3, new[] { handle1, handle2, handle3 }.Distinct(StringComparer.Ordinal).Count());
        Assert.False(registry.Contains("1"));
        Assert.False(registry.Contains(handle3));
        Assert.False(otherRegistry.Contains(handle1));
    }

    [Fact]
    public void TryGet_ReturnsTrueAndObjectForRegisteredHandle()
    {
        var registry = new HandleRegistry();
        var obj = new TestObject { Value = 42 };
        var handleId = registry.Register(obj, "aspire/TestObject");

        var found = registry.TryGet(handleId, out var retrieved, out var typeId);

        Assert.True(found);
        Assert.Same(obj, retrieved);
        Assert.Equal("aspire/TestObject", typeId);
    }

    [Fact]
    public void TryGet_ReturnsFalseForUnregisteredHandle()
    {
        var registry = new HandleRegistry();

        var found = registry.TryGet("999", out var obj, out var typeId);

        Assert.False(found);
        Assert.Null(obj);
        Assert.Null(typeId);
    }

    [Fact]
    public void GetObject_ReturnsObjectForRegisteredHandle()
    {
        var registry = new HandleRegistry();
        var obj = new TestObject { Value = 42 };
        var handleId = registry.Register(obj, "aspire/TestObject");

        var retrieved = registry.GetObject(handleId);

        Assert.Same(obj, retrieved);
    }

    [Fact]
    public void GetObject_ThrowsForUnregisteredHandle()
    {
        var registry = new HandleRegistry();

        Assert.Throws<InvalidOperationException>(() => registry.GetObject("999"));
    }

    [Fact]
    public void GetObjectGeneric_ReturnsTypedObjectForRegisteredHandle()
    {
        var registry = new HandleRegistry();
        var obj = new TestObject { Value = 42 };
        var handleId = registry.Register(obj, "aspire/TestObject");

        var retrieved = registry.GetObject<TestObject>(handleId);

        Assert.Same(obj, retrieved);
        Assert.Equal(42, retrieved.Value);
    }

    [Fact]
    public void GetObjectGeneric_ThrowsForWrongType()
    {
        var registry = new HandleRegistry();
        var obj = new TestObject { Value = 42 };
        var handleId = registry.Register(obj, "aspire/TestObject");

        Assert.Throws<InvalidOperationException>(() => registry.GetObject<string>(handleId));
    }

    [Fact]
    public void GetTypeId_ReturnsTypeIdForRegisteredHandle()
    {
        var registry = new HandleRegistry();
        var handleId = registry.Register(new object(), "aspire.redis/RedisBuilder");

        var typeId = registry.GetTypeId(handleId);

        Assert.Equal("aspire.redis/RedisBuilder", typeId);
    }

    [Fact]
    public void Contains_ReturnsTrueForRegisteredHandle()
    {
        var registry = new HandleRegistry();
        var handleId = registry.Register(new object(), "aspire/Test");

        Assert.True(registry.Contains(handleId));
    }

    [Fact]
    public void Contains_ReturnsFalseForUnregisteredHandle()
    {
        var registry = new HandleRegistry();

        Assert.False(registry.Contains("999"));
    }

    [Fact]
    public void Unregister_RemovesHandle()
    {
        var registry = new HandleRegistry();
        var handleId = registry.Register(new object(), "aspire/Test");

        var removed = registry.Unregister(handleId);

        Assert.True(removed);
        Assert.False(registry.Contains(handleId));
    }

    [Fact]
    public void Unregister_ReturnsFalseForUnregisteredHandle()
    {
        var registry = new HandleRegistry();

        var removed = registry.Unregister("999");

        Assert.False(removed);
    }

    [Fact]
    public void Marshal_RegistersObjectAndReturnsJsonHandle()
    {
        var registry = new HandleRegistry();
        var obj = new TestObject { Value = 42 };

        var json = registry.Marshal(obj, "aspire/TestObject");

        Assert.NotNull(json["$handle"]);
        Assert.NotNull(json["$type"]);
        Assert.Equal("aspire/TestObject", json["$type"]!.GetValue<string>());

        var handleId = json["$handle"]!.GetValue<string>();
        Assert.True(registry.Contains(handleId));
    }

    [Fact]
    public void Count_ReturnsNumberOfRegisteredHandles()
    {
        var registry = new HandleRegistry();

        Assert.Equal(0, registry.Count);

        registry.Register(new object(), "aspire/Test1");
        Assert.Equal(1, registry.Count);

        registry.Register(new object(), "aspire/Test2");
        Assert.Equal(2, registry.Count);
    }

    [Fact]
    public async Task DisposeAsync_DisposesDisposableObjects()
    {
        var registry = new HandleRegistry();
        var disposable = new TestDisposable();
        registry.Register(disposable, "aspire/Disposable");

        await registry.DisposeAsync();

        Assert.True(disposable.Disposed);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task DisposeAsync_DisposesAsyncDisposableObjects()
    {
        var registry = new HandleRegistry();
        var asyncDisposable = new TestAsyncDisposable();
        registry.Register(asyncDisposable, "aspire/AsyncDisposable");

        await registry.DisposeAsync();

        Assert.True(asyncDisposable.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_ShutsDownRunningApplicationOnceBeforeDisposingServices(bool duplicateHandle)
    {
        var service = new BlockingHostedService();
        await using var application = RemoteHostShutdownTestServices.CreateApplication(service);
        // As a guest's run: the run stops the application, and disposing the registry mustn't stop it a second time.
        var run = application.RunAsync(CancellationToken.None);
        await service.Started.Task.DefaultTimeout();
        var registry = new HandleRegistry();
        registry.Register(application, "test/Application");
        if (duplicateHandle)
        {
            registry.Register(application, "test/ApplicationAlias");
        }

        var disposal = registry.DisposeAsync().AsTask();
        try
        {
            await service.Stopping.Task.DefaultTimeout();
            Assert.False(disposal.IsCompleted);
            Assert.False(service.Disposed.Task.IsCompleted);
        }
        finally
        {
            service.ReleaseStopping.TrySetResult();
            await disposal.DefaultTimeout();
        }

        await run.DefaultTimeout();
        Assert.Equal(["started", "stopping", "stopped", "disposed"], service.Events.ToArray());
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task DisposeAsync_StopsOtherHostsOnceBeforeDisposingThem()
    {
        // Disposing a host doesn't run its hosted services' shutdown, even when the host is asynchronously disposable.
        // An object registered under several handles is stopped and disposed once.
        var events = new ConcurrentQueue<string>();
        var host = new RecordingHost(events);
        var registry = new HandleRegistry();
        registry.Register(host, "test/Host");
        registry.Register(host, "test/HostAlias");

        await registry.DisposeAsync().AsTask().DefaultTimeout();

        Assert.Equal(["stop", "dispose"], events.ToArray());
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task ShutDownHostsAsync_StopsHostsOnceAndLeavesDisposalToDisposeAsync()
    {
        // A server that shares its registry shuts the registry's hosts down when it starts to stop, and disposes the
        // registry later. The disposal doesn't shut those hosts down again, and also shuts down a host registered after
        // the shutdown.
        var events = new ConcurrentQueue<string>();
        var host = new RecordingHost(events);
        var lateEvents = new ConcurrentQueue<string>();
        var lateHost = new RecordingHost(lateEvents);
        var disposable = new TestDisposable();
        var registry = new HandleRegistry();
        registry.Register(host, "test/Host");
        registry.Register(disposable, "test/Disposable");

        await registry.ShutDownHostsAsync().DefaultTimeout();
        await registry.ShutDownHostsAsync().DefaultTimeout();

        Assert.Equal(["stop"], events.ToArray());
        Assert.False(disposable.Disposed);
        Assert.Equal(2, registry.Count);

        registry.Register(lateHost, "test/LateHost");
        await registry.DisposeAsync().AsTask().DefaultTimeout();

        Assert.Equal(["stop", "dispose"], events.ToArray());
        Assert.Equal(["stop", "dispose"], lateEvents.ToArray());
        Assert.True(disposable.Disposed);
        Assert.Equal(0, registry.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutDownHostsAsync_AsksEveryHostToStopBeforeWaitingForAny(bool blocksSynchronously)
    {
        // The server bounds the registry's shutdown by its shutdown timeout, and then stops the integration hosts. A host
        // that's slow to stop, even one whose stop blocks before it yields, mustn't keep the others from being asked to
        // stop while the integration hosts still run.
        var first = new BlockingHost { BlocksSynchronously = blocksSynchronously };
        var second = new BlockingHost { BlocksSynchronously = blocksSynchronously };
        var registry = new HandleRegistry();
        registry.Register(first, "test/First");
        registry.Register(second, "test/Second");

        var shutdown = registry.ShutDownHostsAsync();
        try
        {
            await first.Stopping.Task.DefaultTimeout();
            await second.Stopping.Task.DefaultTimeout();
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            first.ReleaseStop.TrySetResult();
            second.ReleaseStop.TrySetResult();
        }

        await shutdown.DefaultTimeout();
    }

    [Fact]
    public async Task DisposeAsync_PreservesDisposalFailuresAndCleansOtherHandles()
    {
        // The run reports a failure of the application's stop to its caller; the registry reports the failures of the
        // disposals, and still disposes the other handles.
        var stoppingException = new InvalidOperationException("Application stopping failed.");
        var disposalException = new IOException("Application disposal failed.");
        var otherDisposalException = new InvalidOperationException("Other handle disposal failed.");
        var service = new BlockingHostedService
        {
            StoppingException = stoppingException,
            DisposalException = disposalException
        };
        service.ReleaseStopping.TrySetResult();
        var application = RemoteHostShutdownTestServices.CreateApplication(service);
        var run = application.RunAsync(CancellationToken.None);
        await service.Started.Task.DefaultTimeout();
        using var otherHandle = new CancellationTokenSource();
        var failingHandle = new BlockingAsyncDisposable { DisposalException = otherDisposalException };
        failingHandle.ReleaseDisposal.TrySetResult();
        var registry = new HandleRegistry();
        registry.Register(application, "test/Application");
        registry.Register(failingHandle, "test/FailingDisposable");
        registry.Register(otherHandle, "test/Disposable");

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => registry.DisposeAsync().AsTask().DefaultTimeout());

        Assert.Equal([disposalException, otherDisposalException], exception.InnerExceptions);
        var runException = await Assert.ThrowsAnyAsync<Exception>(() => run.DefaultTimeout());
        Assert.Contains(stoppingException, runException is AggregateException aggregate ? aggregate.InnerExceptions : [runException]);
        Assert.True(service.Disposed.Task.IsCompletedSuccessfully);
        Assert.Throws<ObjectDisposedException>(() => otherHandle.Token);
        Assert.Equal(0, registry.Count);
    }

    private sealed class TestObject
    {
        public int Value { get; set; }
    }

    private sealed class TestDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class TestAsyncDisposable : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHost(ConcurrentQueue<string> events) : IHost, IAsyncDisposable
    {
        public IServiceProvider Services => throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            events.Enqueue("stop");
            return Task.CompletedTask;
        }

        public void Dispose() => events.Enqueue("dispose");

        public ValueTask DisposeAsync()
        {
            events.Enqueue("dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingHost : IHost
    {
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlocksSynchronously { get; init; }

        public IServiceProvider Services => throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Stopping.TrySetResult();
            if (BlocksSynchronously)
            {
                ReleaseStop.Task.Wait(cancellationToken);
                return Task.CompletedTask;
            }

            return ReleaseStop.Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
        }
    }
}

public class HandleRefTests
{
    [Fact]
    public void FromJsonNode_ReturnsHandleRefForValidHandle()
    {
        var json = new JsonObject { ["$handle"] = "42" };

        var result = HandleRef.FromJsonNode(json);

        Assert.NotNull(result);
        Assert.Equal("42", result.HandleId);
    }

    [Fact]
    public void FromJsonNode_ReturnsNullForNullNode()
    {
        var result = HandleRef.FromJsonNode(null);

        Assert.Null(result);
    }

    [Fact]
    public void FromJsonNode_ReturnsNullForNonObjectNode()
    {
        var json = JsonValue.Create("not an object");

        var result = HandleRef.FromJsonNode(json);

        Assert.Null(result);
    }

    [Fact]
    public void FromJsonNode_ReturnsNullForObjectWithoutHandle()
    {
        var json = new JsonObject { ["name"] = "test", ["value"] = 42 };

        var result = HandleRef.FromJsonNode(json);

        Assert.Null(result);
    }

    [Fact]
    public void FromJsonNode_ThrowsForNonStringHandle()
    {
        var json = new JsonObject { ["$handle"] = 42 };

        // The implementation throws when trying to get a non-string as string
        Assert.Throws<InvalidOperationException>(() => HandleRef.FromJsonNode(json));
    }

    [Fact]
    public void FromJsonNode_WorksWithAdditionalProperties()
    {
        var json = new JsonObject
        {
            ["$handle"] = "1",
            ["$type"] = "aspire/Test",
            ["extra"] = "ignored"
        };

        var result = HandleRef.FromJsonNode(json);

        Assert.NotNull(result);
        Assert.Equal("1", result.HandleId);
    }

    [Fact]
    public void IsHandleRef_ReturnsTrueForHandleObject()
    {
        var json = new JsonObject { ["$handle"] = "1" };

        Assert.True(HandleRef.IsHandleRef(json));
    }

    [Fact]
    public void IsHandleRef_ReturnsFalseForNull()
    {
        Assert.False(HandleRef.IsHandleRef(null));
    }

    [Fact]
    public void IsHandleRef_ReturnsFalseForNonObject()
    {
        var json = JsonValue.Create("string");

        Assert.False(HandleRef.IsHandleRef(json));
    }

    [Fact]
    public void IsHandleRef_ReturnsFalseForObjectWithoutHandle()
    {
        var json = new JsonObject { ["name"] = "test" };

        Assert.False(HandleRef.IsHandleRef(json));
    }

    [Fact]
    public void IsHandleRef_ReturnsTrueEvenWithNonStringHandle()
    {
        // IsHandleRef only checks for key presence, not value type
        var json = new JsonObject { ["$handle"] = 42 };

        Assert.True(HandleRef.IsHandleRef(json));
    }

    [Fact]
    public void Register_ConditionalReferenceExpression_CanBeRetrievedByTypeId()
    {
        var registry = new HandleRegistry();
        var condition = new TestConditionProvider(bool.TrueString);
        var conditional = ReferenceExpression.CreateConditional(
            condition, bool.TrueString, ReferenceExpression.Create($",ssl=true"), ReferenceExpression.Empty);
        var typeId = AtsConstants.ReferenceExpressionTypeId;

        var handleId = registry.Register(conditional, typeId);
        var found = registry.TryGet(handleId, out var retrieved, out var retrievedTypeId);

        Assert.True(found);
        Assert.Same(conditional, retrieved);
        Assert.Equal(typeId, retrievedTypeId);
    }

    private sealed class TestConditionProvider(string value) : IValueProvider, IManifestExpressionProvider
    {
        public string ValueExpression => "test-condition";

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
            => new(value);

        public ValueTask<string?> GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken = default)
            => new(value);
    }
}
