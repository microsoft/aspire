// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text.Json;
using Aspire.Cli.Commands.Sdk;
using Aspire.Cli.Processes;
using Aspire.Cli.Projects;
using Aspire.Cli.Utils;
using Aspire.TypeSystem;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// Fake <see cref="IAppHostServerSession"/> that returns a <see cref="FakeAppHostRpcClient"/>
/// without starting a real process or connecting to a socket.
/// </summary>
internal sealed class FakeAppHostServerSession : IAppHostServerSession
{
    private readonly IAppHostRpcClient _rpcClient;
    private readonly TaskCompletionSource<int> _exit = new();
    private CancellationTokenRegistration _stopRegistration;

    public FakeAppHostServerSession(IAppHostRpcClient? rpcClient = null)
    {
        _rpcClient = rpcClient ?? new FakeAppHostRpcClient();
    }

    public Func<Task>? StartAsyncCallback { get; init; }

    public Func<CancellationToken, Task<IAppHostRpcClient>>? GetRpcClientAsyncCallback { get; init; }

    public bool StartAsyncCalled { get; private set; }

    public int ShutdownExitCode { get; init; }

    public Action? StopRequestedCallback { get; init; }

    public bool StopRequested { get; private set; }

    public bool Disposed { get; private set; }

    public void Complete(int exitCode) => _exit.TrySetResult(exitCode);

    public void SetStopToken(CancellationToken stopRequested)
    {
        _stopRegistration = stopRequested.Register(() =>
        {
            StopRequested = true;
            if (StopRequestedCallback is { } callback)
            {
                callback();
            }
            else
            {
                Complete(ShutdownExitCode);
            }
        });
    }

    public string AuthenticationToken { get; } = "fake-token";

    public string? SocketPath { get; } = "fake.sock";

    public OutputCollector? Output { get; } = new();

    public bool? ServerHasExited { get; set; }

    public int? ServerExitCode { get; set; }

    public bool? HasServerExited => ServerHasExited ?? _exit.Task.IsCompleted;

    public int? TryGetServerExitCode()
    {
        if (ServerHasExited == true)
        {
            return ServerExitCode;
        }

        return _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : null;
    }

    public async Task StartAsync()
    {
        StartAsyncCalled = true;
        if (StartAsyncCallback is not null)
        {
            await StartAsyncCallback();
        }
    }

    public Task<int> WaitForExitAsync() => _exit.Task;

    public Task<IAppHostRpcClient> GetRpcClientAsync(CancellationToken cancellationToken)
        => GetRpcClientAsyncCallback is not null
            ? GetRpcClientAsyncCallback(cancellationToken)
            : Task.FromResult(_rpcClient);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _stopRegistration.Dispose();
        _exit.TrySetResult(ShutdownExitCode);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Fake <see cref="IAppHostServerSessionFactory"/> that hands back a <see cref="FakeAppHostServerSession"/>
/// without building or launching a real AppHost server.
/// </summary>
internal sealed class FakeAppHostServerSessionFactory : IAppHostServerSessionFactory
{
    public IAppHostServerSession? Session { get; init; }

    public Func<IAppHostServerSession>? CreateCallback { get; init; }

    public Dictionary<string, string>? CapturedEnvironmentVariables { get; private set; }

    public ConcurrentQueue<Dictionary<string, string>?> CreatedSessionEnvironments { get; } = new();

    public static FakeAppHostServerSessionFactory CreateForScaffolding(
        IReadOnlyDictionary<string, string>? scaffoldFiles = null,
        IReadOnlyDictionary<string, string>? generatedFiles = null,
        RuntimeSpec? runtimeSpec = null)
    {
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = runtimeSpec,
            ScaffoldAppHostAsyncCallback = (_, _, _, _) =>
                Task.FromResult(scaffoldFiles is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(scaffoldFiles)),
            GenerateCodeAsyncCallback = (_, _) =>
                Task.FromResult(generatedFiles is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(generatedFiles))
        };

        return new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession(rpcClient)
        };
    }

    public IAppHostServerSession Create(
        IAppHostServerProject appHostServerProject,
        Dictionary<string, string>? environmentVariables,
        bool debug,
        IProcessTreeGracefulShutdownSignaler? gracefulShutdownSignaler,
        IGracefulShutdownWindow? shutdownService,
        bool isolateConsole,
        bool ownsProject,
        CancellationToken stopRequested)
    {
        CapturedEnvironmentVariables = environmentVariables is null ? null : new Dictionary<string, string>(environmentVariables);
        CreatedSessionEnvironments.Enqueue(CapturedEnvironmentVariables);
        var session = CreateCallback?.Invoke() ?? Session ?? new FakeAppHostServerSession();
        if (session is FakeAppHostServerSession fake)
        {
            fake.SetStopToken(stopRequested);
        }

        return session;
    }
}

/// <summary>
/// Fake RPC client that returns empty results for all operations.
/// Used to exercise code paths that run after RPC connection without needing a real server.
/// Members are virtual so a test can override just the call it exercises.
/// </summary>
internal class FakeAppHostRpcClient : IAppHostRpcClient
{
    public RuntimeSpec? RuntimeSpec { get; init; }
    public Func<string, string, string?, CancellationToken, Task<Dictionary<string, string>>>? ScaffoldAppHostAsyncCallback { get; init; }
    public Func<string, CancellationToken, Task<Dictionary<string, string>>>? GenerateCodeAsyncCallback { get; init; }
    public Func<string, object?[], CancellationToken, Task<object?>>? InvokeAsyncCallback { get; init; }

    public virtual Task<RuntimeSpec> GetRuntimeSpecAsync(string languageId, CancellationToken cancellationToken)
        => Task.FromResult(RuntimeSpec ?? new RuntimeSpec
        {
            Language = languageId,
            DisplayName = "Fake",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec { Command = "node", Args = ["apphost.js"] }
        });

    public virtual Task<Dictionary<string, string>> ScaffoldAppHostAsync(string languageId, string targetPath, string? projectName, CancellationToken cancellationToken)
        => ScaffoldAppHostAsyncCallback is not null
            ? ScaffoldAppHostAsyncCallback(languageId, targetPath, projectName, cancellationToken)
            : throw new NotSupportedException();

    public virtual Task<Dictionary<string, string>> GenerateCodeAsync(string languageId, CancellationToken cancellationToken)
        => GenerateCodeAsyncCallback?.Invoke(languageId, cancellationToken)
            ?? Task.FromResult(new Dictionary<string, string>());

    public virtual Task<Dictionary<string, string>> GenerateCodeForAssemblyAsync(string languageId, string assemblyName, CancellationToken cancellationToken)
        => Task.FromResult(new Dictionary<string, string>());

    public virtual Task<CapabilitiesInfo> GetCapabilitiesAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public virtual Task<CapabilitiesInfo> GetCapabilitiesForAssembliesAsync(IReadOnlyList<string> assemblyNames, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public virtual Task<JsonElement> ExportApiAsync(string languageId, string packageName, string packageVersion, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public virtual async Task<T> InvokeAsync<T>(string methodName, object?[] parameters, CancellationToken cancellationToken)
    {
        var invoke = InvokeAsyncCallback ?? throw new NotSupportedException();
        var result = await invoke(methodName, parameters, cancellationToken);
        return result is T value ? value : throw new InvalidOperationException("Fake RPC result has an unexpected type.");
    }

    public virtual async Task InvokeAsync(string methodName, object?[] parameters, CancellationToken cancellationToken)
    {
        var invoke = InvokeAsyncCallback ?? throw new NotSupportedException();
        await invoke(methodName, parameters, cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
