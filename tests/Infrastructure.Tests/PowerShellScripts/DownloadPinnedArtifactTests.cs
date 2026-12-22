// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for .github/scripts/download-pinned-artifact.ps1
/// </summary>
public sealed class DownloadPinnedArtifactTests : IDisposable
{
    private static readonly byte[] s_payload = Encoding.UTF8.GetBytes(new string('a', 4096));
    private static readonly string s_payloadSha256 = Convert.ToHexStringLower(SHA256.HashData(s_payload));

    private readonly TemporaryWorkspace _workspace;
    private readonly string _scriptPath;
    private readonly ITestOutputHelper _output;

    public DownloadPinnedArtifactTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _scriptPath = Path.Combine(RepoRoot.Path, ".github", "scripts", "download-pinned-artifact.ps1");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DownloadsAndVerifiesArtifactOnFirstAttempt()
    {
        using var server = new FaultInjectingServer(Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256);

        result.EnsureSuccessful();
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task RetriesWhenConnectionIsResetDuringResponse()
    {
        using var server = new FaultInjectingServer(Fault.ResetMidBody, Fault.ResetMidBody, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256);

        result.EnsureSuccessful();
        Assert.Equal(3, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task RetriesWhenServerReturnsTransientError()
    {
        using var server = new FaultInjectingServer(Fault.ServiceUnavailable, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task WaitsForRetryAfterWhenThrottled()
    {
        using var server = new FaultInjectingServer(Fault.TooManyRequests, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.Contains("(HTTP 429); retrying in 1s", result.Output);
        var timestamps = server.RequestTimestamps;
        Assert.True(Stopwatch.GetElapsedTime(timestamps[0], timestamps[1]) >= TimeSpan.FromSeconds(0.9));
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsAndLeavesNoPartialFileWhenEveryAttemptIsReset()
    {
        using var server = new FaultInjectingServer(Fault.ResetMidBody, Fault.ResetMidBody, Fault.ResetMidBody, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256, maxAttempts: 3);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("failed after 3 attempt(s)", result.Output);
        Assert.Equal(3, server.RequestCount);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryNonTransientHttpErrors()
    {
        using var server = new FaultInjectingServer(Fault.NotFound, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, s_payloadSha256);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("(HTTP 404)", result.Output);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsWithoutRetryWhenChecksumDoesNotMatch()
    {
        using var server = new FaultInjectingServer(Fault.None, Fault.None);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, new string('0', 64));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Checksum verification failed", result.Output);
        Assert.Equal(1, server.RequestCount);
    }

    private async Task<CommandResult> RunScript(FaultInjectingServer server, string outFile, string expectedSha256, int maxAttempts = 4)
    {
        using var cmd = new PowerShellCommand(_scriptPath, _output).WithTimeout(TimeSpan.FromMinutes(2));
        return await cmd.ExecuteAsync(
            "-Uri", $"\"{server.Uri}\"",
            "-OutFile", $"\"{outFile}\"",
            "-ExpectedSha256", $"\"{expectedSha256}\"",
            "-MaxAttempts", maxAttempts.ToString(CultureInfo.InvariantCulture),
            "-RetryBaseDelaySeconds", "0");
    }

    private enum Fault
    {
        None,
        ResetMidBody,
        ServiceUnavailable,
        TooManyRequests,
        NotFound
    }

    /// <summary>
    /// Serves <see cref="s_payload"/> and applies one scripted fault per request, in order.
    /// Requests beyond the script are served normally.
    /// </summary>
    private sealed class FaultInjectingServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Queue<Fault> _faults;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serverTask;
        private readonly ConcurrentQueue<long> _requestTimestamps = new();
        private int _requestCount;

        public FaultInjectingServer(params Fault[] faults)
        {
            _faults = new Queue<Fault>(faults);
            // Bind port 0 and keep the socket so the OS-assigned port stays reserved for this server.
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _serverTask = Task.Run(() => RunAsync(_cts.Token));
        }

        public string Uri => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/artifact";

        public int RequestCount => Volatile.Read(ref _requestCount);

        public IReadOnlyList<long> RequestTimestamps => _requestTimestamps.ToArray();

        private async Task RunAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The listener was stopped or the test is done.
                    return;
                }

                // Requests are handled one at a time, so the fault queue needs no synchronization.
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        await ReadRequestHeadersAsync(stream, token).ConfigureAwait(false);
                        _requestTimestamps.Enqueue(Stopwatch.GetTimestamp());
                        Interlocked.Increment(ref _requestCount);
                        var fault = _faults.Count > 0 ? _faults.Dequeue() : Fault.None;
                        await RespondAsync(client, stream, fault, token).ConfigureAwait(false);
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        // Best-effort: a failed request must not stop the server loop.
                    }
                }
            }
        }

        private static async Task ReadRequestHeadersAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new byte[8192];
            var received = 0;
            while (buffer.AsSpan(0, received).IndexOf("\r\n\r\n"u8) < 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(received), token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }
                received += read;
            }
        }

        private static async Task RespondAsync(TcpClient client, NetworkStream stream, Fault fault, CancellationToken token)
        {
            switch (fault)
            {
                case Fault.ServiceUnavailable:
                    await WriteHeadersAsync(stream, "503 Service Unavailable", 0, token).ConfigureAwait(false);
                    return;
                case Fault.TooManyRequests:
                    await WriteHeadersAsync(stream, "429 Too Many Requests", 0, token, "Retry-After: 1\r\n").ConfigureAwait(false);
                    return;
                case Fault.NotFound:
                    await WriteHeadersAsync(stream, "404 Not Found", 0, token).ConfigureAwait(false);
                    return;
                case Fault.ResetMidBody:
                    // Promise the full body, send a prefix, then reset the connection like
                    // "An existing connection was forcibly closed by the remote host".
                    await WriteHeadersAsync(stream, "200 OK", s_payload.Length, token).ConfigureAwait(false);
                    await stream.WriteAsync(s_payload.AsMemory(0, 16), token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                    client.Client.LingerState = new LingerOption(true, 0);
                    return;
                default:
                    await WriteHeadersAsync(stream, "200 OK", s_payload.Length, token).ConfigureAwait(false);
                    await stream.WriteAsync(s_payload, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                    return;
            }
        }

        private static async Task WriteHeadersAsync(NetworkStream stream, string status, int contentLength, CancellationToken token, string extraHeaders = "")
        {
            var headers = $"HTTP/1.1 {status}\r\nContent-Length: {contentLength.ToString(CultureInfo.InvariantCulture)}\r\n{extraHeaders}Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _serverTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
