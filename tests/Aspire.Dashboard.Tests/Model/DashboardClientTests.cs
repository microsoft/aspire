// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Terminal;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Semver;
using Xunit;
using DashboardResources = Aspire.Dashboard.Resources.Resources;

namespace Aspire.Dashboard.Tests.Model;

public sealed class DashboardClientTests(ITestOutputHelper testOutputHelper) : IDisposable
{
    [Fact]
    public async Task TerminalStream_EndedBeforeHandshakeClosesWithCompletionStatusAndDisposesCall()
    {
        var channel = Channel.CreateUnbounded<TerminalServerFrame>();
        channel.Writer.TryWrite(new TerminalServerFrame { Ended = true });
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentQueue<TerminalClientFrame>();
        using var call = new AsyncDuplexStreamingCall<TerminalClientFrame, TerminalServerFrame>(
            new ClientStreamWriter<TerminalClientFrame>
            {
                OnWrite = frame =>
                {
                    writes.Enqueue(frame);
                    return Task.CompletedTask;
                }
            },
            new AsyncStreamReader<TerminalServerFrame>(channel: channel.Reader),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => disposed.TrySetResult());
        using var stream = new GrpcTerminalClientStream(call, "terminal");
        var dashboardClient = new TestDashboardClient(attachTerminal: (_, _) => Task.FromResult<Stream>(stream));
        var sessions = new TerminalViewSessionRegistry();
        using var session = sessions.Create("/api/apphost-terminal?terminalId=terminal", readOnly: false);
        using var host = await BuildTerminalTestHostAsync(dashboardClient, sessions);
        var client = host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Origin = "https://dashboard.example.com";
        using var socket = await client.ConnectAsync(
            new Uri($"wss://dashboard.example.com/api/apphost-terminal?terminalId=terminal&viewId={session.Id}"), CancellationToken.None).DefaultTimeout();
        var buffer = new byte[64];

        Assert.True(stream.TerminalEnded);
        await session.Ended.DefaultTimeout();
        Assert.True(session.ReadOnly);
        var handshakeWrites = writes.ToArray();
        Assert.NotEmpty(handshakeWrites);
        // Input already in flight must not reach the AppHost after authoritative completion.
        await socket.SendAsync("""{"type":"input","text":"ignored"}"""u8.ToArray(), WebSocketMessageType.Text,
            true, CancellationToken.None).DefaultTimeout();
        var message = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).DefaultTimeout();
        Assert.Equal(WebSocketMessageType.Close, message.MessageType);
        Assert.Equal((WebSocketCloseStatus)4000, message.CloseStatus);
        Assert.Equal("Terminal ended", message.CloseStatusDescription);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Received", CancellationToken.None).DefaultTimeout();
        await disposed.Task.DefaultTimeout();
        Assert.Equal(handshakeWrites, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalStream_EndedFrameIsDistinctFromTransportEof(bool ended)
    {
        using var call = new AsyncDuplexStreamingCall<TerminalClientFrame, TerminalServerFrame>(
            new ClientStreamWriter<TerminalClientFrame>(),
            new AsyncStreamReader<TerminalServerFrame>(
            [
                new TerminalServerFrame(),
                new TerminalServerFrame { Data = ByteString.CopyFromUtf8("output") },
                new TerminalServerFrame { Ended = ended }
            ]),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });
        using var stream = new GrpcTerminalClientStream(call, "terminal");
        var buffer = new byte[3];

        Assert.Equal(3, await stream.ReadAsync(buffer));
        Assert.Equal("out"u8.ToArray(), buffer);
        Assert.False(stream.TerminalEnded);
        Assert.Equal(3, await stream.ReadAsync(buffer));
        Assert.Equal("put"u8.ToArray(), buffer);
        Assert.False(stream.TerminalEnded);
        Assert.Equal(0, await stream.ReadAsync(buffer));
        Assert.Equal(ended, stream.TerminalEnded);
        Assert.Equal(0, await stream.ReadAsync(buffer));
    }

    [Fact]
    public async Task TerminalStream_EndedBeforeHandshakeDoesNotWaitForMoreFrames()
    {
        var channel = Channel.CreateUnbounded<TerminalServerFrame>();
        channel.Writer.TryWrite(new TerminalServerFrame { Ended = true });
        using var call = new AsyncDuplexStreamingCall<TerminalClientFrame, TerminalServerFrame>(
            new ClientStreamWriter<TerminalClientFrame>(),
            new AsyncStreamReader<TerminalServerFrame>(channel: channel.Reader),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });
        using var stream = new GrpcTerminalClientStream(call, "terminal");

        // The server keeps the RPC open until the proxy consumes this status and disconnects.
        Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().DefaultTimeout());
        Assert.True(stream.TerminalEnded);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.NotFound)]
    public async Task TerminalStream_RpcReadFailurePreservesStatusAsStreamError(StatusCode statusCode)
    {
        var error = new RpcException(new Status(statusCode, "Terminal transport failed."));
        var channel = Channel.CreateUnbounded<TerminalServerFrame>();
        channel.Writer.TryComplete(error);
        using var call = new AsyncDuplexStreamingCall<TerminalClientFrame, TerminalServerFrame>(
            new ClientStreamWriter<TerminalClientFrame>(),
            new AsyncStreamReader<TerminalServerFrame>(channel: channel.Reader),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });
        using var stream = new GrpcTerminalClientStream(call, "terminal");

        var exception = await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(new byte[1]).AsTask());

        Assert.Same(error, exception.InnerException);
        Assert.False(stream.TerminalEnded);
    }

    [Theory]
    [InlineData(StatusCode.NotFound, true)]
    [InlineData(StatusCode.FailedPrecondition, true)]
    [InlineData(StatusCode.Unavailable, false)]
    [InlineData(StatusCode.DeadlineExceeded, false)]
    public async Task TerminalStream_HandshakeFailurePreservesPermanentAndTransientStatus(StatusCode statusCode, bool permanentFailure)
    {
        var channel = Channel.CreateUnbounded<TerminalServerFrame>();
        channel.Writer.TryComplete(new RpcException(new Status(statusCode, "Terminal is unavailable.")));
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var call = new AsyncDuplexStreamingCall<TerminalClientFrame, TerminalServerFrame>(
            new ClientStreamWriter<TerminalClientFrame> { OnWrite = _ => Task.CompletedTask },
            new AsyncStreamReader<TerminalServerFrame>(channel: channel.Reader),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => disposed.TrySetResult());
        using var stream = new GrpcTerminalClientStream(call, "terminal");
        var dashboardClient = new TestDashboardClient(attachTerminal: (_, _) => Task.FromResult<Stream>(stream));
        var sessions = new TerminalViewSessionRegistry();
        using var session = sessions.Create("/api/apphost-terminal?terminalId=terminal", readOnly: false);
        using var host = await BuildTerminalTestHostAsync(dashboardClient, sessions);
        var client = host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Origin = "https://dashboard.example.com";
        var uri = new Uri($"wss://dashboard.example.com/api/apphost-terminal?terminalId=terminal&viewId={session.Id}");

        if (permanentFailure)
        {
            using var socket = await client.ConnectAsync(uri, CancellationToken.None).DefaultTimeout();
            var message = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[64]), CancellationToken.None).DefaultTimeout();

            Assert.Equal(WebSocketMessageType.Close, message.MessageType);
            Assert.Equal((WebSocketCloseStatus)4000, message.CloseStatus);
            Assert.Equal("Terminal ended", message.CloseStatusDescription);
            await session.Ended.DefaultTimeout();
            Assert.True(session.ReadOnly);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Received", CancellationToken.None).DefaultTimeout();
        }
        else
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(uri, CancellationToken.None).DefaultTimeout());

            Assert.Contains(StatusCodes.Status503ServiceUnavailable.ToString(System.Globalization.CultureInfo.InvariantCulture), exception.Message);
            Assert.False(session.Ended.IsCompleted);
            Assert.False(session.ReadOnly);
        }

        await disposed.Task.DefaultTimeout();
        // The proxy classifies the RPC status; the stream never received an Ended frame.
        Assert.False(stream.TerminalEnded);
    }

    private static Task<IHost> BuildTerminalTestHostAsync(IDashboardClient dashboardClient, TerminalViewSessionRegistry sessions)
    {
        return new HostBuilder()
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.Run(context =>
                    {
                        context.Request.Scheme = "https";
                        context.Request.Host = new HostString("dashboard.example.com");
                        return TerminalWebSocketProxy.HandleAppHostTerminalAsync(context, dashboardClient, sessions, NullLogger.Instance, "test");
                    });
                }))
            .StartAsync();
    }

    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder =>
    {
        builder.AddXunit(testOutputHelper, LogLevel.Trace, DateTimeOffset.UtcNow);
        builder.SetMinimumLevel(LogLevel.Trace);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("test-password")]
    public async Task FileCertificate_LoadsPkcs12WithPrivateKey(string? password)
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=Dashboard client test", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        X509Certificate2? loadedCertificate = null;
        try
        {
            var path = Path.Combine(workspace.Path, "client.pfx");
            File.WriteAllBytes(path, certificate.Export(X509ContentType.Pkcs12, password));

            await using var client = CreateResourceServiceClient(
                clientCertificate: new ResourceServiceClientCertificateOptions
                {
                    Source = DashboardClientCertificateSource.File,
                    FilePath = path,
                    Password = password
                },
                configureHttpHandler: handler =>
                {
                    Assert.NotNull(handler.SslOptions.ClientCertificates);
                    loadedCertificate = Assert.IsType<X509Certificate2>(Assert.Single(handler.SslOptions.ClientCertificates.Cast<X509Certificate>()));
                });

            Assert.NotNull(loadedCertificate);
            Assert.Equal(certificate.RawData, loadedCertificate.RawData);
            Assert.True(loadedCertificate.HasPrivateKey);
        }
        finally
        {
            loadedCertificate?.Dispose();
        }
    }

    [Theory]
    [InlineData("der")]
    [InlineData("pem")]
    [InlineData("pkcs7")]
    [InlineData("invalid")]
    public void FileCertificate_RejectsNonPkcs12(string format)
    {
        using var certificate = TestCertificateLoader.GetTestCertificate();
        var data = format switch
        {
            "der" => certificate.RawData,
            "pem" => Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()),
            "pkcs7" => new X509Certificate2Collection(certificate).Export(X509ContentType.Pkcs7)!,
            "invalid" => new byte[] { 1, 2, 3 },
            _ => throw new InvalidOperationException()
        };
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var path = Path.Combine(workspace.Path, "client.pfx");
        File.WriteAllBytes(path, data);

        Assert.ThrowsAny<CryptographicException>(() => CreateResourceServiceClient(
            clientCertificate: new ResourceServiceClientCertificateOptions
            {
                Source = DashboardClientCertificateSource.File,
                FilePath = path
            }));
    }

    [Fact]
    public void FileCertificate_IncorrectPassword()
    {
        Assert.ThrowsAny<CryptographicException>(() => CreateResourceServiceClient(
            clientCertificate: new ResourceServiceClientCertificateOptions
            {
                Source = DashboardClientCertificateSource.File,
                FilePath = TestCertificateLoader.TestCertificatePath,
                Password = "incorrect-password"
            }));
    }

    [Fact]
    public void FileCertificate_MissingFile()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var path = Path.Combine(workspace.Path, "missing.pfx");
        var exception = Assert.Throws<CryptographicException>(() => CreateResourceServiceClient(
            clientCertificate: new ResourceServiceClientCertificateOptions
            {
                Source = DashboardClientCertificateSource.File,
                FilePath = path
            }));
        Assert.Equal(path, Assert.IsType<FileNotFoundException>(exception.InnerException).FileName);
    }

    [Fact]
    public async Task SubscribeResources_OnCancel_ChannelRemoved()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetInitialDataReceived();

        IDashboardClient client = instance;

        var cts = new CancellationTokenSource();

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);

        var (_, subscription) = await client.SubscribeResourcesAsync(CancellationToken.None).DefaultTimeout();

        Assert.Equal(1, instance.OutgoingResourceSubscriberCount);

        var readTask = Task.Run(async () =>
        {
            await foreach (var item in subscription.WithCancellation(cts.Token))
            {
            }
        });

        cts.Cancel();

        await TaskHelpers.WaitIgnoreCancelAsync(readTask).DefaultTimeout();

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);
    }

    [Fact]
    public async Task SubscribeResources_OnDispose_ChannelRemoved()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetInitialDataReceived();

        IDashboardClient client = instance;

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);

        var (_, subscription) = await client.SubscribeResourcesAsync(CancellationToken.None).DefaultTimeout();

        Assert.Equal(1, instance.OutgoingResourceSubscriberCount);

        var readTask = Task.Run(async () =>
        {
            await foreach (var item in subscription)
            {
            }
        });

        await instance.DisposeAsync().DefaultTimeout();

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);

        await TaskHelpers.WaitIgnoreCancelAsync(readTask).DefaultTimeout();
    }

    [Fact]
    public async Task SubscribeResources_ThrowsIfDisposed()
    {
        await using IDashboardClient client = CreateResourceServiceClient();

        await client.DisposeAsync().DefaultTimeout();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SubscribeResourcesAsync(CancellationToken.None)).DefaultTimeout();
    }

    [Fact]
    public async Task SubscribeResources_IncreasesSubscriberCount()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetInitialDataReceived();

        IDashboardClient client = instance;

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);

        _ = await client.SubscribeResourcesAsync(CancellationToken.None).DefaultTimeout();

        Assert.Equal(1, instance.OutgoingResourceSubscriberCount);

        await instance.DisposeAsync().DefaultTimeout();

        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);
    }

    [Fact]
    public async Task SubscribeResources_HasInitialData_InitialDataReturned()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        var cts = new CancellationTokenSource();

        var subscribeTask = client.SubscribeResourcesAsync(CancellationToken.None);

        Assert.False(subscribeTask.IsCompleted);
        Assert.Equal(0, instance.OutgoingResourceSubscriberCount);

        instance.SetInitialDataReceived([new Resource
        {
            Name = "test",
            CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow),
        }]);

        var (initialData, subscription) = await subscribeTask.DefaultTimeout();

        Assert.Single(initialData);
    }

    [Fact]
    public async Task SubscribeConsoleLogs_ReceivesAndPersistsLogs()
    {
        var repositoryWriter = new RecordingResourceRepositoryWriter();
        await using var instance = CreateResourceServiceClient(resourceRepositoryWriter: repositoryWriter);
        instance.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ConsoleLogUpdates =
            [
                new WatchResourceConsoleLogsUpdate
                {
                    LogLines =
                    {
                        new ConsoleLogLine { LineNumber = 1, Text = "Hello", IsStdErr = false }
                    }
                }
            ]
        });

        var batches = new List<IReadOnlyList<ResourceLogLine>>();
        await foreach (var batch in instance.SubscribeConsoleLogs("api", CancellationToken.None))
        {
            batches.Add(batch);
        }

        var line = Assert.Single(Assert.Single(batches));
        Assert.Equal(new ResourceLogLine(1, "Hello", false), line);
        var persistedLogs = Assert.Single(repositoryWriter.ConsoleLogs);
        Assert.Equal("api", persistedLogs.ResourceName);
        Assert.Equal("Hello", Assert.Single(persistedLogs.LogLines).Text);
        Assert.Equal("api", Assert.Single(repositoryWriter.LoadedConsoleLogs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenResourcesReady_WaitsForInitialSnapshotPersistence(bool emptySnapshot)
    {
        var updates = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var persisting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingResourceRepositoryWriter
        {
            OnReplaceResourcesAsync = async _ =>
            {
                persisting.TrySetResult();
                await persisted.Task;
            }
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient { ResourceUpdatesChannel = updates.Reader });
        var ready = client.WhenResourcesReady;
        await client.WhenConnected.DefaultTimeout();
        var subscription = client.SubscribeResourcesAsync(CancellationToken.None);
        Assert.False(ready.IsCompleted);
        Assert.False(subscription.IsCompleted);

        try
        {
            var initialData = new InitialResourceData();
            if (!emptySnapshot)
            {
                initialData.Resources.Add(new Resource { Name = "shell", CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow) });
            }
            await updates.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = initialData });
            await persisting.Task.DefaultTimeout();
            Assert.False(ready.IsCompleted);
            Assert.False(subscription.IsCompleted);

            persisted.SetResult();
            await ready.DefaultTimeout();
            var (snapshot, _) = await subscription.DefaultTimeout();
            Assert.Equal(emptySnapshot ? [] : ["shell"], snapshot.Select(r => r.Name));
            Assert.Equal(emptySnapshot ? [] : ["shell"], client.GetResources().Select(r => r.Name));
        }
        finally
        {
            persisted.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenResourcesReady_InteractionReconnectPreservesResourceReadiness(bool resourcesReceived)
    {
        var resources = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var firstInteractions = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var secondInteractions = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactionSubscriptions = 0;
        var resourceSubscriptions = 0;
        await using var client = CreateResourceServiceClient();
        client.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdatesProvider = () =>
            {
                Interlocked.Increment(ref resourceSubscriptions);
                return resources.Reader;
            },
            InteractionUpdatesProvider = () => Interlocked.Increment(ref interactionSubscriptions) == 1
                ? firstInteractions.Reader : secondInteractions.Reader
        });
        client.ConnectionStateChanged += state =>
        {
            if (state == DashboardConnectionState.Disconnected)
            {
                disconnected.TrySetResult();
            }
            else if (state == DashboardConnectionState.Connected && disconnected.Task.IsCompleted)
            {
                recovered.TrySetResult();
            }
        };
        var ready = client.WhenResourcesReady;
        await client.WhenConnected.DefaultTimeout();
        if (resourcesReceived)
        {
            await resources.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
            await ready.DefaultTimeout();
        }

        firstInteractions.Writer.Complete(new RpcException(new Status(StatusCode.Unavailable, "Interaction stream disconnected")));
        await disconnected.Task.DefaultTimeout();
        Assert.Same(ready, client.WhenResourcesReady);
        Assert.Equal(resourcesReceived, ready.IsCompleted);

        await secondInteractions.Writer.WriteAsync(new WatchInteractionsResponseUpdate { InteractionId = 1 });
        await recovered.Task.DefaultTimeout();
        Assert.Same(ready, client.WhenResourcesReady);
        Assert.Equal(resourcesReceived, ready.IsCompleted);
        if (!resourcesReceived)
        {
            await resources.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
        }
        await ready.DefaultTimeout();
        var (snapshot, _) = await client.SubscribeResourcesAsync(CancellationToken.None).DefaultTimeout();
        Assert.Empty(snapshot);
        Assert.Equal(1, Volatile.Read(ref resourceSubscriptions));
        Assert.Equal(2, Volatile.Read(ref interactionSubscriptions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenResourcesReady_ResourceReconnectWaitsForPersistedSnapshot(bool failStream)
    {
        var first = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var second = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var third = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var subscriptionsStarted = Channel.CreateUnbounded<int>();
        var persisting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptionCount = 0;
        var snapshotCount = 0;
        var writer = new RecordingResourceRepositoryWriter
        {
            OnReplaceResourcesAsync = async _ =>
            {
                if (Interlocked.Increment(ref snapshotCount) == 2)
                {
                    persisting.TrySetResult();
                    await persisted.Task;
                }
            }
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdatesProvider = () =>
            {
                var attempt = Interlocked.Increment(ref subscriptionCount);
                subscriptionsStarted.Writer.TryWrite(attempt);
                return attempt switch
                {
                    1 => first.Reader,
                    2 => second.Reader,
                    _ => third.Reader
                };
            }
        });
        var ready = client.WhenResourcesReady;
        Assert.Equal(1, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());
        await first.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
        await ready.DefaultTimeout();

        try
        {
            first.Writer.Complete(failStream ? new RpcException(new Status(StatusCode.Unavailable, "Resource stream disconnected")) : null);
            Assert.Equal(2, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());
            var replacementReady = client.WhenResourcesReady;
            Assert.NotSame(ready, replacementReady);
            Assert.False(replacementReady.IsCompleted);
            var subscription = client.SubscribeResourcesAsync(CancellationToken.None);
            Assert.False(subscription.IsCompleted);

            // A retry before its initial snapshot must retain the task that callers are already waiting on.
            second.Writer.Complete(failStream ? new RpcException(new Status(StatusCode.Unavailable, "Resource stream disconnected again")) : null);
            Assert.Equal(3, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());
            Assert.Same(replacementReady, client.WhenResourcesReady);

            await third.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
            await persisting.Task.DefaultTimeout();
            Assert.False(replacementReady.IsCompleted);
            Assert.False(subscription.IsCompleted);

            persisted.SetResult();
            await replacementReady.DefaultTimeout();
            var (snapshot, _) = await subscription.DefaultTimeout();
            Assert.Empty(snapshot);
        }
        finally
        {
            persisted.TrySetResult();
        }
    }

    [Fact]
    public async Task SubscribeInteractions_OnCancel_ChannelRemoved()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        var cts = new CancellationTokenSource();

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);

        var subscription = client.SubscribeInteractionsAsync(CancellationToken.None);

        Assert.Equal(1, instance.OutgoingInteractionSubscriberCount);

        var readTask = Task.Run(async () =>
        {
            await foreach (var item in subscription.WithCancellation(cts.Token))
            {
            }
        });

        cts.Cancel();

        await TaskHelpers.WaitIgnoreCancelAsync(readTask).DefaultTimeout();

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);
    }

    [Fact]
    public async Task SubscribeInteractions_OnDispose_ChannelRemoved()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);

        var subscription = client.SubscribeInteractionsAsync(CancellationToken.None);

        Assert.Equal(1, instance.OutgoingInteractionSubscriberCount);

        var readTask = Task.Run(async () =>
        {
            await foreach (var item in subscription)
            {
            }
        });

        await instance.DisposeAsync().DefaultTimeout();

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);

        await TaskHelpers.WaitIgnoreCancelAsync(readTask).DefaultTimeout();
    }

    [Fact]
    public async Task SubscribeInteractions_ThrowsIfDisposed()
    {
        await using IDashboardClient client = CreateResourceServiceClient();

        await client.DisposeAsync().DefaultTimeout();

        Assert.Throws<ObjectDisposedException>(() => client.SubscribeInteractionsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SubscribeInteractions_IncreasesSubscriberCount()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);

        _ = client.SubscribeInteractionsAsync(CancellationToken.None);

        Assert.Equal(1, instance.OutgoingInteractionSubscriberCount);

        await instance.DisposeAsync().DefaultTimeout();

        Assert.Equal(0, instance.OutgoingInteractionSubscriberCount);
    }

    [Fact]
    public async Task WhenConnected_InteractionMethodUnimplemented_InteractionWatchCompleted()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient());

        await instance.WhenConnected.DefaultTimeout();

        await instance.InteractionWatchCompleteTask.DefaultTimeout();
    }

    [Theory]
    [InlineData("", null, "Aspire")]
    [InlineData(" \t", "Configured", "Configured")]
    [InlineData("", " ", "Aspire")]
    [InlineData("Service", "Configured", "Service")]
    public async Task ApplicationName_ServiceNameFallsBackToConfiguredName(string serviceName, string? configuredName, string expected)
    {
        await using var instance = CreateResourceServiceClient(applicationName: configuredName);
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { ApplicationName = serviceName });

        await instance.WhenConnected.DefaultTimeout();

        Assert.Equal(expected, instance.ApplicationName);
    }

    [Fact]
    public async Task ConnectionState_InitialState_IsConnecting()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        Assert.Equal(DashboardConnectionState.Connecting, client.ConnectionState);
    }

    [Fact]
    public async Task WhenConnected_AmbientActivity_DoesNotFlowToConnection()
    {
        await using var instance = CreateResourceServiceClient();
        var serviceClient = new MockDashboardServiceClient();
        instance.SetDashboardServiceClient(serviceClient);

        using var activity = new Activity("request").Start();

        await instance.WhenConnected.DefaultTimeout();

        Assert.Null(serviceClient.ActivityOnGetApplicationInformation);
    }

    [Fact]
    public async Task WatchResources_IconKeysResolvedFromStreamIconTable()
    {
        const string sharedData = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        const string otherData = "<svg xmlns='http://www.w3.org/2000/svg'><rect width='1'/></svg>";
        var updates = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var persistedSnapshots = Channel.CreateUnbounded<IReadOnlyList<Resource>>();
        var persistedChanges = Channel.CreateUnbounded<IReadOnlyList<WatchResourcesChange>>();
        var writer = new RecordingResourceRepositoryWriter
        {
            OnReplaceResourcesAsync = resources => persistedSnapshots.Writer.WriteAsync(resources).AsTask(),
            OnApplyChangesAsync = changes => persistedChanges.Writer.WriteAsync(changes).AsTask()
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient { ResourceUpdatesChannel = updates.Reader });
        await client.WhenConnected.DefaultTimeout();
        var subscriptionTask = client.SubscribeResourcesAsync(CancellationToken.None);

        var initialData = new InitialResourceData
        {
            Icons = { ["0"] = sharedData },
            Resources = { CreateResource("first", "0") }
        };
        await updates.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = initialData });
        var (snapshot, subscription) = await subscriptionTask.DefaultTimeout();
        Assert.Equal(sharedData, Assert.Single(snapshot).IconSvg);
        // The live dashboard reads resources from the persisted repository, so icons must be resolved before persistence.
        var persistedSnapshot = Assert.Single(await persistedSnapshots.Reader.ReadAsync().AsTask().DefaultTimeout());
        Assert.Equal((sharedData, false), (persistedSnapshot.IconSvg, persistedSnapshot.HasIconKey));

        // Later messages reference images sent earlier on the stream and only carry images that are new.
        var unknown = CreateResource("unknown", "2");
        unknown.IconSvg = otherData;
        var changes = new WatchResourcesChanges
        {
            Icons = { ["1"] = otherData },
            Value =
            {
                new WatchResourcesChange { Upsert = CreateResource("second", "0") },
                new WatchResourcesChange { Upsert = CreateResource("third", "1") },
                new WatchResourcesChange { Upsert = unknown }
            }
        };
        await updates.Writer.WriteAsync(new WatchResourcesUpdate { Changes = changes });

        await using var enumerator = subscription.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync().AsTask().DefaultTimeout());
        Assert.Collection(enumerator.Current,
            change => Assert.Equal(("second", sharedData), (change.Resource.Name, change.Resource.IconSvg)),
            change => Assert.Equal(("third", otherData), (change.Resource.Name, change.Resource.IconSvg)),
            change => Assert.Equal(("unknown", null), (change.Resource.Name, change.Resource.IconSvg)));
        Assert.Collection(await persistedChanges.Reader.ReadAsync().AsTask().DefaultTimeout(),
            change => Assert.Equal((sharedData, false), (change.Upsert.HasIconSvg ? change.Upsert.IconSvg : null, change.Upsert.HasIconKey)),
            change => Assert.Equal((otherData, false), (change.Upsert.HasIconSvg ? change.Upsert.IconSvg : null, change.Upsert.HasIconKey)),
            change => Assert.Equal(((string?)null, false), (change.Upsert.HasIconSvg ? change.Upsert.IconSvg : null, change.Upsert.HasIconKey)));
    }

    [Fact]
    public async Task WatchResources_IconTableResetOnReconnect()
    {
        const string firstStreamData = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        const string secondStreamData = "<svg xmlns='http://www.w3.org/2000/svg'><rect width='1'/></svg>";
        var first = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var second = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var persistedSnapshots = Channel.CreateUnbounded<IReadOnlyList<Resource>>();
        var subscriptionCount = 0;
        var writer = new RecordingResourceRepositoryWriter
        {
            OnReplaceResourcesAsync = resources => persistedSnapshots.Writer.WriteAsync(resources).AsTask()
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdatesProvider = () => Interlocked.Increment(ref subscriptionCount) == 1 ? first.Reader : second.Reader
        });
        await client.WhenConnected.DefaultTimeout();

        await first.Writer.WriteAsync(new WatchResourcesUpdate
        {
            InitialData = new InitialResourceData
            {
                Icons = { ["0"] = firstStreamData, ["1"] = firstStreamData },
                Resources = { CreateResource("a", "0"), CreateResource("b", "1") }
            }
        });
        await persistedSnapshots.Reader.ReadAsync().AsTask().DefaultTimeout();
        first.Writer.Complete();

        // The new stream reuses key "0" for a different image and never defines "1"; neither may resolve to stream 1's images.
        await second.Writer.WriteAsync(new WatchResourcesUpdate
        {
            InitialData = new InitialResourceData
            {
                Icons = { ["0"] = secondStreamData },
                Resources = { CreateResource("a", "0"), CreateResource("b", "1") }
            }
        });
        Assert.Collection(await persistedSnapshots.Reader.ReadAsync().AsTask().DefaultTimeout(),
            resource => Assert.Equal(("a", secondStreamData), (resource.Name, resource.HasIconSvg ? resource.IconSvg : null)),
            resource => Assert.Equal(("b", (string?)null), (resource.Name, resource.HasIconSvg ? resource.IconSvg : null)));
    }

    [Fact]
    public async Task WatchResources_IconsSentAheadOfInitialDataAreResolved()
    {
        const string firstData = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        const string secondData = "<svg xmlns='http://www.w3.org/2000/svg'><rect width='1'/></svg>";
        var updates = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var persistedSnapshots = Channel.CreateUnbounded<IReadOnlyList<Resource>>();
        var writer = new RecordingResourceRepositoryWriter
        {
            OnReplaceResourcesAsync = resources => persistedSnapshots.Writer.WriteAsync(resources).AsTask()
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient { ResourceUpdatesChannel = updates.Reader });
        await client.WhenConnected.DefaultTimeout();

        // The resource service bounds message size by sending images that don't fit in the initial data ahead
        // of it, in messages that carry no changes.
        await updates.Writer.WriteAsync(new WatchResourcesUpdate { Changes = new WatchResourcesChanges { Icons = { ["0"] = firstData } } });
        await updates.Writer.WriteAsync(new WatchResourcesUpdate
        {
            InitialData = new InitialResourceData
            {
                Icons = { ["1"] = secondData },
                Resources = { CreateResource("a", "0"), CreateResource("b", "1") }
            }
        });

        Assert.Collection(await persistedSnapshots.Reader.ReadAsync().AsTask().DefaultTimeout(),
            resource => Assert.Equal(("a", firstData), (resource.Name, resource.IconSvg)),
            resource => Assert.Equal(("b", secondData), (resource.Name, resource.IconSvg)));
    }

    [Fact]
    public async Task WatchResources_IconOnlyMessageBeforeInitialDataDoesNotCompleteReconnect()
    {
        var first = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var second = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var third = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var subscriptionsStarted = Channel.CreateUnbounded<int>();
        var persistedChanges = Channel.CreateUnbounded<IReadOnlyList<WatchResourcesChange>>();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new List<DashboardConnectionState>();
        var subscriptionCount = 0;
        var writer = new RecordingResourceRepositoryWriter
        {
            OnApplyChangesAsync = changes => persistedChanges.Writer.WriteAsync(changes).AsTask()
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdatesProvider = () =>
            {
                var attempt = Interlocked.Increment(ref subscriptionCount);
                subscriptionsStarted.Writer.TryWrite(attempt);
                return attempt switch
                {
                    1 => first.Reader,
                    2 => second.Reader,
                    _ => third.Reader
                };
            }
        });
        await client.WhenConnected.DefaultTimeout();
        Assert.Equal(1, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());
        await first.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
        await client.WhenResourcesReady.DefaultTimeout();

        client.ConnectionStateChanged += state =>
        {
            lock (states)
            {
                states.Add(state);
            }

            if (state == DashboardConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };
        first.Writer.Complete(new RpcException(new Status(StatusCode.Unavailable, "Resource stream disconnected")));
        Assert.Equal(2, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());

        // The new stream fails after sending images but before its initial data. The dashboard still shows the
        // previous stream's resources, so it must not report itself connected.
        await second.Writer.WriteAsync(new WatchResourcesUpdate { Changes = new WatchResourcesChanges { Icons = { ["0"] = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>" } } });
        second.Writer.Complete(new RpcException(new Status(StatusCode.Unavailable, "Resource stream disconnected again")));
        Assert.Equal(3, await subscriptionsStarted.Reader.ReadAsync().AsTask().DefaultTimeout());
        lock (states)
        {
            Assert.Equal(
                [DashboardConnectionState.Disconnected, DashboardConnectionState.Connecting, DashboardConnectionState.Disconnected, DashboardConnectionState.Connecting],
                states);
        }
        Assert.False(client.WhenResourcesReady.IsCompleted);
        // An image-only message has no changes to persist either.
        Assert.False(persistedChanges.Reader.TryRead(out _));

        await third.Writer.WriteAsync(new WatchResourcesUpdate { InitialData = new InitialResourceData() });
        await recovered.Task.DefaultTimeout();
        await client.WhenResourcesReady.DefaultTimeout();
    }

    [Fact]
    public async Task WatchResources_IconsNoLongerUsedByAnyResourceAreDropped()
    {
        const string firstData = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        const string secondData = "<svg xmlns='http://www.w3.org/2000/svg'><rect width='1'/></svg>";
        var updates = Channel.CreateUnbounded<WatchResourcesUpdate>();
        var persistedChanges = Channel.CreateUnbounded<IReadOnlyList<WatchResourcesChange>>();
        var writer = new RecordingResourceRepositoryWriter
        {
            OnApplyChangesAsync = changes => persistedChanges.Writer.WriteAsync(changes).AsTask()
        };
        await using var client = CreateResourceServiceClient(resourceRepositoryWriter: writer);
        client.SetDashboardServiceClient(new MockDashboardServiceClient { ResourceUpdatesChannel = updates.Reader });
        await client.WhenConnected.DefaultTimeout();

        await updates.Writer.WriteAsync(new WatchResourcesUpdate
        {
            InitialData = new InitialResourceData
            {
                Icons = { ["0"] = firstData },
                Resources = { CreateResource("a", "0"), CreateResource("b", "0") }
            }
        });

        // "0" stays while "b" uses it, then is dropped once "b" is deleted. The resource service never references
        // a dropped key again, so a later reference to one is treated like any other unknown key.
        await WriteChangesAsync(new WatchResourcesChanges
        {
            Icons = { ["1"] = secondData },
            Value = { new WatchResourcesChange { Upsert = CreateResource("a", "1") } }
        });
        Assert.Equal(secondData, await ReadUpsertedIconAsync());
        await WriteChangesAsync(new WatchResourcesChanges { Value = { new WatchResourcesChange { Upsert = CreateResource("c", "0") } } });
        Assert.Equal(firstData, await ReadUpsertedIconAsync());
        await WriteChangesAsync(new WatchResourcesChanges
        {
            Value =
            {
                new WatchResourcesChange { Delete = new ResourceDeletion { ResourceName = "b" } },
                new WatchResourcesChange { Delete = new ResourceDeletion { ResourceName = "c" } }
            }
        });
        await persistedChanges.Reader.ReadAsync().AsTask().DefaultTimeout();
        await WriteChangesAsync(new WatchResourcesChanges { Value = { new WatchResourcesChange { Upsert = CreateResource("d", "0") } } });
        Assert.Null(await ReadUpsertedIconAsync());

        Task WriteChangesAsync(WatchResourcesChanges changes) => updates.Writer.WriteAsync(new WatchResourcesUpdate { Changes = changes }).AsTask();

        async Task<string?> ReadUpsertedIconAsync()
        {
            var upsert = Assert.Single(await persistedChanges.Reader.ReadAsync().AsTask().DefaultTimeout()).Upsert;
            return upsert.HasIconSvg ? upsert.IconSvg : null;
        }
    }

    private static Resource CreateResource(string name, string iconKey) => new()
    {
        Name = name,
        DisplayName = name,
        CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow),
        IconKey = iconKey
    };

    [Fact]
    public async Task WatchResources_ResponseCreatesActivity()
    {
        using var activitySource = new DashboardActivitySource();
        await using var instance = CreateResourceServiceClient(activitySource);
        instance.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdates =
            [
                new WatchResourcesUpdate { InitialData = new InitialResourceData() },
                new WatchResourcesUpdate { Changes = new WatchResourcesChanges() }
            ]
        });
        var activities = new ConcurrentQueue<Activity>();
        var activitiesReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ActivityListenerHelper.Create(activitySource.ActivitySource, onActivityStopped: activity =>
        {
            activities.Enqueue(activity);
            if (activities.Count == 2)
            {
                activitiesReceived.TrySetResult();
            }
        });

        _ = instance.WhenConnected;
        await activitiesReceived.Task.DefaultTimeout();
        await instance.DisposeAsync().DefaultTimeout();

        Assert.Collection(
            activities,
            activity => AssertActivity(activity, WatchResourcesUpdate.KindOneofCase.InitialData),
            activity => AssertActivity(activity, WatchResourcesUpdate.KindOneofCase.Changes));

        static void AssertActivity(Activity activity, WatchResourcesUpdate.KindOneofCase kind)
        {
            Assert.Equal(DashboardActivitySource.ActivitySourceName, activity.Source.Name);
            Assert.Equal("Process resource update", activity.OperationName);
            Assert.Equal(ActivityKind.Consumer, activity.Kind);
            Assert.Equal(kind.ToString(), activity.GetTagItem("aspire.dashboard.resource_update.type"));
        }
    }

    [Fact]
    public async Task ConnectionState_SetConnected_FiresEvent()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;
        var stateChanges = new List<DashboardConnectionState>();
        client.ConnectionStateChanged += stateChanges.Add;

        instance.SetConnectionStateForTesting(DashboardConnectionState.Connected);

        Assert.Equal(DashboardConnectionState.Connected, client.ConnectionState);
        Assert.Single(stateChanges);
        Assert.Equal(DashboardConnectionState.Connected, stateChanges[0]);
    }

    [Fact]
    public async Task ConnectionState_DuplicateState_DoesNotFireEvent()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;
        var stateChanges = new List<DashboardConnectionState>();
        client.ConnectionStateChanged += stateChanges.Add;

        instance.SetConnectionStateForTesting(DashboardConnectionState.Connected);
        instance.SetConnectionStateForTesting(DashboardConnectionState.Connected);

        Assert.Single(stateChanges);
    }

    [Fact]
    public async Task ConnectionState_DisconnectedResetsWhenConnected()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;
        var stateChanges = new List<DashboardConnectionState>();
        client.ConnectionStateChanged += stateChanges.Add;

        // Transition through Connected then to Disconnected.
        instance.SetConnectionStateForTesting(DashboardConnectionState.Connected);
        instance.SetConnectionStateForTesting(DashboardConnectionState.Disconnected);

        Assert.Equal(DashboardConnectionState.Disconnected, client.ConnectionState);
        Assert.Collection(stateChanges,
            s => Assert.Equal(DashboardConnectionState.Connected, s),
            s => Assert.Equal(DashboardConnectionState.Disconnected, s));
    }

    [Fact]
    public async Task ReconnectAsync_CancelsDelay()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;

        // ReconnectAsync should not throw even when there's no active delay.
        await client.ReconnectAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ConnectionState_ConcurrentSetSameState_FiresEventOnce()
    {
        await using var instance = CreateResourceServiceClient();

        IDashboardClient client = instance;
        var eventCount = 0;
        client.ConnectionStateChanged += _ => Interlocked.Increment(ref eventCount);

        // Simulate concurrent calls from both watch tasks transitioning to Disconnected.
        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
        {
            instance.SetConnectionStateForTesting(DashboardConnectionState.Disconnected);
        }));
        await Task.WhenAll(tasks).DefaultTimeout();

        // The event should fire exactly once because the lock prevents duplicate transitions.
        Assert.Equal(1, eventCount);
    }

    [Fact]
    public async Task WatchWithRecovery_RepeatedFailures_FiresMultipleDisconnectedEvents()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { FailOnWatchResources = true });

        IDashboardClient client = instance;
        var disconnectedCount = 0;
        var disconnectedSemaphore = new SemaphoreSlim(0);
        client.ConnectionStateChanged += state =>
        {
            if (state == DashboardConnectionState.Disconnected)
            {
                Interlocked.Increment(ref disconnectedCount);
                disconnectedSemaphore.Release();
            }
        };

        // Trigger the connection without awaiting it. The first watch failure can reset
        // WhenConnected before the getter returns, leaving it waiting for a reconnect that never succeeds.
        _ = instance.WhenConnected;

        // Wait for at least 3 Disconnected events to prove each retry fires a new event.
        // Without the Connecting transition between retries, only 1 Disconnected event would fire.
        for (var i = 0; i < 3; i++)
        {
            await disconnectedSemaphore.WaitAsync().DefaultTimeout();
        }

        Assert.True(disconnectedCount >= 3, $"Expected at least 3 Disconnected events but got {disconnectedCount}.");
    }

    [Fact]
    public async Task ConnectWithRetry_LogsErrorWithTroubleshootingLink()
    {
        var testSink = new TestSink();
        _loggerFactory.AddProvider(new TestLoggerProvider(testSink));

        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { FailOnGetApplicationInformation = true });

        IDashboardClient client = instance;
        var disconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += state =>
        {
            if (state == DashboardConnectionState.Disconnected)
            {
                disconnectedTcs.TrySetResult();
            }
        };

        // Trigger the connection attempt which will fail on GetApplicationInformationAsync.
        _ = client.WhenConnected;

        // Wait for the first Disconnected event which means the error has been logged.
        await disconnectedTcs.Task.DefaultTimeout();

        var errorLog = testSink.Writes.FirstOrDefault(w => w.LogLevel == LogLevel.Error);
        Assert.NotNull(errorLog);
        Assert.Contains("https://aka.ms/aspire/dashboard-apphost-connection-failed", errorLog.Message);
    }

    [Fact]
    public async Task ConnectWithRetry_UnsupportedDashboardVersion_SetsUnsupportedState()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { MinDashboardVersion = "99.0.0" });

        IDashboardClient client = instance;
        var unsupportedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += state =>
        {
            if (state == DashboardConnectionState.Unsupported)
            {
                unsupportedTcs.TrySetResult();
            }
        };

        _ = client.WhenConnected;

        await unsupportedTcs.Task.DefaultTimeout();

        Assert.Equal(DashboardConnectionState.Unsupported, client.ConnectionState);
        Assert.False(client.WhenConnected.IsCompleted);
    }

    [Theory]
    [InlineData("13.5.0", "13.5.0", true)]
    [InlineData("13.5.0-dev", "13.5.0", true)]
    [InlineData("13.5.0-preview.1.26307.2", "13.5.0", true)]
    [InlineData("13.6.0", "13.5.0", true)]
    [InlineData("14.0.0", "13.5.0", true)]
    [InlineData("13.5.1", "13.5.0", true)]
    [InlineData("13.4.0", "13.5.0", false)]
    [InlineData("13.4.9", "13.5.0", false)]
    [InlineData("12.0.0", "13.5.0", false)]
    [InlineData("13.5.0-dev", "13.5.1", false)]
    [InlineData("13.5.0", null, true)]
    [InlineData("13.5.0", "", true)]
    [InlineData(null, "13.5.0", false)]
    [InlineData(null, null, true)]
    [InlineData(null, "", true)]
    public void IsDashboardVersionSufficient_ReturnsExpectedResult(string? dashboardVersion, string? requiredVersion, bool expected)
    {
        var dashboard = dashboardVersion is not null ? SemVersion.Parse(dashboardVersion, SemVersionStyles.Any) : null;

        var result = DashboardClient.IsDashboardVersionSufficient(dashboard, requiredVersion);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0.0.0")]
    [InlineData("1.0.0")]
    public async Task ConnectWithRetry_CompatibleMinVersion_SetsConnectedState(string minDashboardVersion)
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { MinDashboardVersion = minDashboardVersion });

        IDashboardClient client = instance;
        var connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += state =>
        {
            if (state == DashboardConnectionState.Connected)
            {
                connectedTcs.TrySetResult();
            }
        };

        _ = client.WhenConnected;

        await connectedTcs.Task.DefaultTimeout();

        Assert.Equal(DashboardConnectionState.Connected, client.ConnectionState);
    }

    [Fact]
    public async Task ExecuteResourceCommandAsync_AppHostUnavailable_ReturnsClearFailure()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { FailOnExecuteResourceCommand = true });

        var response = await instance.ExecuteResourceCommandAsync(
            "api",
            "Project",
            CreateCommand(),
            new ExecuteResourceCommandOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(Aspire.Dashboard.Model.ResourceCommandResponseKind.Failed, response.Kind);
        Assert.Equal("Localized:ResourceCommandAppHostDisconnected", response.Message);
        Assert.Equal(response.Message, response.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteResourceCommandAsync_ClientCancellation_ReturnsAppHostDisconnectedFailure()
    {
        await using var instance = CreateResourceServiceClient();
        instance.SetDashboardServiceClient(new MockDashboardServiceClient { CancelExecuteResourceCommandOnCallCancellation = true });

        var commandTask = instance.ExecuteResourceCommandAsync(
            "api",
            "Project",
            CreateCommand(),
            new ExecuteResourceCommandOptions(),
            CancellationToken.None);

        await instance.DisposeAsync().DefaultTimeout();

        var response = await commandTask.DefaultTimeout();

        Assert.Equal(Aspire.Dashboard.Model.ResourceCommandResponseKind.Failed, response.Kind);
        Assert.Equal("Localized:ResourceCommandAppHostDisconnected", response.Message);
        Assert.Equal(response.Message, response.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscribeTerminals_StreamEnds_ResubscribesWithSnapshot(bool failStream)
    {
        var first = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var second = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var disposed = Channel.CreateUnbounded<bool>();
        var subscriptions = 0;
        var service = new MockDashboardServiceClient
        {
            ResourceUpdatesChannel = Channel.CreateUnbounded<WatchResourcesUpdate>().Reader,
            TerminalUpdatesProvider = () => Interlocked.Increment(ref subscriptions) == 1 ? first.Reader : second.Reader,
            OnTerminalWatchDisposed = () => disposed.Writer.TryWrite(true)
        };
        await using var client = CreateResourceServiceClient();
        client.SetDashboardServiceClient(service);
        await using var updates = client.SubscribeTerminalsAsync(CancellationToken.None).GetAsyncEnumerator();

        var initial = new WatchTerminalsUpdate { Snapshot = new TerminalDescriptorList() };
        await first.Writer.WriteAsync(initial);
        Assert.True(await updates.MoveNextAsync().AsTask().DefaultTimeout());
        Assert.Same(initial, updates.Current);

        var recovery = new WatchTerminalsUpdate
        {
            Snapshot = new TerminalDescriptorList
            {
                Terminals = { new TerminalDescriptor { TerminalId = "recovered", Title = "Recovered" } },
                ActivatedTerminalId = "recovered"
            }
        };
        await first.Writer.WriteAsync(recovery);
        Assert.True(await updates.MoveNextAsync().AsTask().DefaultTimeout());
        Assert.Same(recovery, updates.Current);
        Assert.Equal(1, Volatile.Read(ref subscriptions));

        first.Writer.Complete(failStream ? new RpcException(new Status(StatusCode.Unavailable, "Disconnected")) : null);
        var replacement = new WatchTerminalsUpdate
        {
            Snapshot = new TerminalDescriptorList
            {
                Terminals = { new TerminalDescriptor { TerminalId = "replacement", Title = "Replacement" } }
            }
        };
        await second.Writer.WriteAsync(replacement);

        Assert.True(await updates.MoveNextAsync().AsTask().DefaultTimeout());
        Assert.Same(replacement, updates.Current);
        Assert.Equal(2, Volatile.Read(ref subscriptions));
        Assert.True(await disposed.Reader.ReadAsync().AsTask().DefaultTimeout());
        await updates.DisposeAsync().DefaultTimeout();
        Assert.True(await disposed.Reader.ReadAsync().AsTask().DefaultTimeout());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SubscribeTerminals_Cancellation_StopsActiveStreamOrRecovery(bool disposeClient, bool duringRecovery)
    {
        var channel = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var streamDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MockDashboardServiceClient
        {
            ResourceUpdatesChannel = Channel.CreateUnbounded<WatchResourcesUpdate>().Reader,
            TerminalUpdatesProvider = () => channel.Reader,
            OnTerminalWatchDisposed = () => streamDisposed.TrySetResult()
        };
        await using var client = CreateResourceServiceClient();
        client.SetDashboardServiceClient(service);
        using var cts = new CancellationTokenSource();
        await using var updates = client.SubscribeTerminalsAsync(cts.Token).GetAsyncEnumerator();
        await channel.Writer.WriteAsync(new WatchTerminalsUpdate { Snapshot = new TerminalDescriptorList() });
        Assert.True(await updates.MoveNextAsync().AsTask().DefaultTimeout());

        var next = updates.MoveNextAsync().AsTask();
        if (duringRecovery)
        {
            channel.Writer.Complete();
            await streamDisposed.Task.DefaultTimeout();
        }

        if (disposeClient)
        {
            await client.DisposeAsync().DefaultTimeout();
        }
        else
        {
            await cts.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
        await streamDisposed.Task.DefaultTimeout();
    }

    [Fact]
    public async Task SubscribeTerminals_Cancellation_StopsConnectionWait()
    {
        await using var client = CreateResourceServiceClient();
        client.SetDashboardServiceClient(new MockDashboardServiceClient { FailOnGetApplicationInformation = true });
        using var cts = new CancellationTokenSource();
        await using var updates = client.SubscribeTerminalsAsync(cts.Token).GetAsyncEnumerator();

        var next = updates.MoveNextAsync().AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
    }

    [Fact]
    public async Task SubscribeTerminals_Unimplemented_CompletesWithoutRetry()
    {
        var channel = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        channel.Writer.Complete(new RpcException(new Status(StatusCode.Unimplemented, "Older AppHost")));
        var subscriptions = 0;
        await using var client = CreateResourceServiceClient();
        client.SetDashboardServiceClient(new MockDashboardServiceClient
        {
            ResourceUpdatesChannel = Channel.CreateUnbounded<WatchResourcesUpdate>().Reader,
            TerminalUpdatesProvider = () =>
            {
                Interlocked.Increment(ref subscriptions);
                return channel.Reader;
            }
        });
        await using var updates = client.SubscribeTerminalsAsync(CancellationToken.None).GetAsyncEnumerator();

        Assert.False(await updates.MoveNextAsync().AsTask().DefaultTimeout());
        Assert.Equal(1, Volatile.Read(ref subscriptions));
    }

    private sealed class MockDashboardServiceClient : Aspire.DashboardService.Proto.V1.DashboardService.DashboardServiceClient
    {
        public bool FailOnWatchResources { get; init; }
        public bool FailOnGetApplicationInformation { get; init; }
        public bool FailOnExecuteResourceCommand { get; init; }
        public bool CancelExecuteResourceCommandOnCallCancellation { get; init; }
        public string ApplicationName { get; init; } = "TestApplication";
        public string MinDashboardVersion { get; init; } = "";
        public IReadOnlyList<WatchResourceConsoleLogsUpdate> ConsoleLogUpdates { get; init; } = [];
        public IReadOnlyList<WatchResourcesUpdate> ResourceUpdates { get; init; } = [];
        public ChannelReader<WatchResourcesUpdate>? ResourceUpdatesChannel { get; init; }
        public Func<ChannelReader<WatchResourcesUpdate>>? ResourceUpdatesProvider { get; init; }
        public Func<ChannelReader<WatchInteractionsResponseUpdate>>? InteractionUpdatesProvider { get; init; }
        public Func<ChannelReader<WatchTerminalsUpdate>>? TerminalUpdatesProvider { get; init; }
        public Action? OnTerminalWatchDisposed { get; init; }
        public Activity? ActivityOnGetApplicationInformation { get; private set; }
        private int _resourceUpdatesReturned;

        public override AsyncServerStreamingCall<WatchTerminalsUpdate> WatchTerminals(WatchTerminalsRequest request, CallOptions options)
        {
            return new AsyncServerStreamingCall<WatchTerminalsUpdate>(
                new AsyncStreamReader<WatchTerminalsUpdate>(channel: TerminalUpdatesProvider?.Invoke()),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => OnTerminalWatchDisposed?.Invoke());
        }

        public override AsyncServerStreamingCall<WatchResourceConsoleLogsUpdate> WatchResourceConsoleLogs(WatchResourceConsoleLogsRequest request, CallOptions options)
        {
            return new AsyncServerStreamingCall<WatchResourceConsoleLogsUpdate>(
                new AsyncStreamReader<WatchResourceConsoleLogsUpdate>(ConsoleLogUpdates),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { });
        }

        public override AsyncDuplexStreamingCall<WatchInteractionsRequestUpdate, WatchInteractionsResponseUpdate> WatchInteractions(CallOptions options)
        {
            return new AsyncDuplexStreamingCall<WatchInteractionsRequestUpdate, WatchInteractionsResponseUpdate>(
                new ClientStreamWriter<WatchInteractionsRequestUpdate>(),
                new AsyncStreamReader<WatchInteractionsResponseUpdate>(channel: InteractionUpdatesProvider?.Invoke()),
                Task.FromResult(new Metadata()),
                () => InteractionUpdatesProvider is null ? new Status(StatusCode.Unimplemented, "Unimplemented!") : Status.DefaultSuccess,
                () => new Metadata(),
                () => { });
        }

        public override AsyncUnaryCall<ApplicationInformationResponse> GetApplicationInformationAsync(ApplicationInformationRequest request, CallOptions options)
        {
            ActivityOnGetApplicationInformation = Activity.Current;
            if (FailOnGetApplicationInformation)
            {
                return new AsyncUnaryCall<ApplicationInformationResponse>(
                    Task.FromException<ApplicationInformationResponse>(new RpcException(new Status(StatusCode.Unavailable, "Service unavailable"))),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.Unavailable, "Service unavailable"),
                    () => new Metadata(),
                    () => { });
            }

            return new AsyncUnaryCall<ApplicationInformationResponse>(
                Task.FromResult(new ApplicationInformationResponse
                {
                    ApplicationName = ApplicationName,
                    MinDashboardVersion = MinDashboardVersion
                }),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { });
        }

        public override AsyncUnaryCall<ResourceCommandResponse> ExecuteResourceCommandAsync(ResourceCommandRequest request, CallOptions options)
        {
            if (CancelExecuteResourceCommandOnCallCancellation)
            {
                return new AsyncUnaryCall<ResourceCommandResponse>(
                    WaitForCallCancellationAsync(options.CancellationToken),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.Cancelled, "Cancelled"),
                    () => new Metadata(),
                    () => { });
            }

            if (FailOnExecuteResourceCommand)
            {
                return new AsyncUnaryCall<ResourceCommandResponse>(
                    Task.FromException<ResourceCommandResponse>(new RpcException(new Status(StatusCode.Unavailable, "Service unavailable"))),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.Unavailable, "Service unavailable"),
                    () => new Metadata(),
                    () => { });
            }

            return new AsyncUnaryCall<ResourceCommandResponse>(
                Task.FromResult(new ResourceCommandResponse
                {
                    Kind = Aspire.DashboardService.Proto.V1.ResourceCommandResponseKind.Succeeded
                }),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { });
        }

        private static async Task<ResourceCommandResponse> WaitForCallCancellationAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "Cancelled"));
            }

            throw new InvalidOperationException("The command should only complete when the call is canceled.");
        }

        public override AsyncServerStreamingCall<WatchResourcesUpdate> WatchResources(WatchResourcesRequest request, CallOptions options)
        {
            var reader = FailOnWatchResources
                ? (IAsyncStreamReader<WatchResourcesUpdate>)new FailingAsyncStreamReader<WatchResourcesUpdate>()
                : new AsyncStreamReader<WatchResourcesUpdate>(
                    Interlocked.Exchange(ref _resourceUpdatesReturned, 1) == 0 ? ResourceUpdates : [],
                    ResourceUpdatesProvider?.Invoke() ?? ResourceUpdatesChannel);

            return new AsyncServerStreamingCall<WatchResourcesUpdate>(
                reader,
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { });
        }
    }

    private sealed class FailingAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        public T Current { get; } = default!;

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Service unavailable"));
        }
    }

    private sealed class AsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        private readonly Queue<T> _items;
        private readonly ChannelReader<T>? _channel;

        public AsyncStreamReader(IEnumerable<T>? items = null, ChannelReader<T>? channel = null)
        {
            _items = new Queue<T>(items ?? []);
            _channel = channel;
        }

        public T Current { get; private set; } = default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (_items.TryDequeue(out var item))
            {
                Current = item;
                return true;
            }

            if (_channel is { } channel)
            {
                while (await channel.WaitToReadAsync(cancellationToken))
                {
                    if (channel.TryRead(out var update))
                    {
                        Current = update;
                        return true;
                    }
                }
            }

            return false;
        }
    }

    private sealed class RecordingResourceRepositoryWriter : IResourceRepositoryWriter
    {
        public List<(string ResourceName, IReadOnlyList<ConsoleLogLine> LogLines)> ConsoleLogs { get; } = [];
        public List<string> LoadedConsoleLogs { get; } = [];
        public Func<IReadOnlyList<Resource>, Task>? OnReplaceResourcesAsync { get; init; }
        public Func<IReadOnlyList<WatchResourcesChange>, Task>? OnApplyChangesAsync { get; init; }

        public Task ReplaceResourcesAsync(IReadOnlyList<Resource> resources)
        {
            return OnReplaceResourcesAsync?.Invoke(resources) ?? Task.CompletedTask;
        }

        public Task ApplyChangesAsync(IReadOnlyList<WatchResourcesChange> changes)
        {
            return OnApplyChangesAsync?.Invoke(changes) ?? Task.CompletedTask;
        }

        public Task MarkConsoleLogsLoadedAsync(string resourceName)
        {
            LoadedConsoleLogs.Add(resourceName);
            return Task.CompletedTask;
        }

        public Task AddConsoleLogsAsync(string resourceName, IReadOnlyList<ConsoleLogLine> logLines)
        {
            ConsoleLogs.Add((resourceName, logLines));
            return Task.CompletedTask;
        }

        public Task ClearConsoleLogsAsync(IReadOnlyList<string> resourceNames, DateTime clearDate) => Task.CompletedTask;
    }

    private sealed class ClientStreamWriter<T> : IClientStreamWriter<T>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Func<T, Task>? OnWrite { get; init; }

        public Task CompleteAsync()
        {
            throw new NotImplementedException();
        }

        public Task WriteAsync(T message)
        {
            return OnWrite?.Invoke(message) ?? throw new NotImplementedException();
        }

        public Task WriteAsync(T message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteAsync(message);
        }
    }

    private DashboardClient CreateResourceServiceClient(
        DashboardActivitySource? activitySource = null,
        IResourceRepositoryWriter? resourceRepositoryWriter = null,
        string? applicationName = null,
        ResourceServiceClientCertificateOptions? clientCertificate = null,
        Action<SocketsHttpHandler>? configureHttpHandler = null)
    {
        var options = new DashboardOptions
        {
            ApplicationName = applicationName,
            ResourceServiceClient =
            {
                AuthMode = ResourceClientAuthMode.Unsecured,
                Url = "http://localhost:12345"
            }
        };
        if (clientCertificate is not null)
        {
            options.ResourceServiceClient.AuthMode = ResourceClientAuthMode.Certificate;
            options.ResourceServiceClient.ClientCertificate = clientCertificate;
        }

        options.ResourceServiceClient.TryParseOptions(out _);

        return new DashboardClient(
            activitySource ?? new DashboardActivitySource(),
            _loggerFactory,
            new ConfigurationManager(),
            Options.Create(options),
            new MockKnownPropertyLookup(),
            new TestStringLocalizer<DashboardResources>(),
            resourceRepositoryWriter: resourceRepositoryWriter ?? new RecordingResourceRepositoryWriter(),
            configureHttpHandler: configureHttpHandler);
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
    }

    private static CommandViewModel CreateCommand()
    {
        return new CommandViewModel(
            "restart",
            CommandViewModelState.Enabled,
            "Restart",
            "Restart API",
            confirmationMessage: string.Empty,
            [],
            isHighlighted: false,
            iconName: string.Empty,
            iconVariant: Microsoft.FluentUI.AspNetCore.Components.IconVariant.Regular);
    }
}
