// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Executes .github/scripts/download-pinned-artifact.ps1 against a local server that can reset the
/// connection while the response body is being sent, as the VS Code Marketplace did in CI.
/// </summary>
public sealed class DownloadPinnedArtifactTests : IDisposable
{
    private static readonly byte[] s_payload = Encoding.ASCII.GetBytes(new string('x', 100_000));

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
    public async Task RetriesWhenConnectionIsResetWhileReadingBody()
    {
        using var server = new FlakyDownloadServer(failingResponses: 2, failureStatusCode: null);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 4);

        result.EnsureSuccessful();
        Assert.Equal(3, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
        Assert.Matches(@"(?i)(connection reset by peer|forcibly closed by the remote host).*Retrying in", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DefaultAttemptLimitSurvivesRepeatedConnectionResets()
    {
        using var server = new FlakyDownloadServer(failingResponses: 3, failureStatusCode: null);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: null);

        result.EnsureSuccessful();
        Assert.Equal(4, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    [RequiresTools(["pwsh"])]
    public async Task RetriesWhenServerReturnsRetryableStatus(int statusCode)
    {
        using var server = new FlakyDownloadServer(failingResponses: 1, failureStatusCode: statusCode);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task HonorsRetryAfterHeader()
    {
        using var server = new FlakyDownloadServer(failingResponses: 1, failureStatusCode: 429, retryAfterSeconds: 2);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.True(
            server.RequestTimes[1] - server.RequestTimes[0] >= TimeSpan.FromSeconds(1.8),
            $"Retried after {server.RequestTimes[1] - server.RequestTimes[0]}, expected to wait for Retry-After.");
    }

    [Theory]
    [RequiresTools(["pwsh"])]
    [InlineData(3600)]
    [InlineData(99999999999)] // Overflows Int32, which HttpClient's typed Retry-After parser rejects.
    public async Task FailsWithoutRetryingWhenRetryAfterIsTooLong(long retryAfterSeconds)
    {
        using var server = new FlakyDownloadServer(failingResponses: 1, failureStatusCode: 429, retryAfterSeconds: retryAfterSeconds);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Contains("exceeds the 120s limit", result.Output);
        Assert.Contains("Response status code does not indicate success: 429 (Error)", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsAfterDefaultAttemptLimitWhenConnectionKeepsResetting()
    {
        using var server = new FlakyDownloadServer(failingResponses: int.MaxValue, failureStatusCode: null);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: null);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(4, server.RequestCount);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryWhenServerReturnsNotFound()
    {
        using var server = new FlakyDownloadServer(failingResponses: int.MaxValue, failureStatusCode: 404);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 4);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryWhenChecksumDoesNotMatch()
    {
        using var server = new FlakyDownloadServer(failingResponses: 0, failureStatusCode: null);
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        var wrongSha256 = new string('0', 64);

        var result = await RunScript(server, outFile, wrongSha256, maxAttempts: 4);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Contains("Checksum verification failed", result.Output);
    }

    private async Task<CommandResult> RunScript(FlakyDownloadServer server, string outFile, string expectedSha256, int? maxAttempts)
    {
        using var cmd = new PowerShellCommand(_scriptPath, _output)
            .WithTimeout(TimeSpan.FromMinutes(2));

        var args = new List<string>
        {
            "-Uri", $"\"{server.Uri}\"",
            "-OutFile", $"\"{outFile}\"",
            "-ExpectedSha256", expectedSha256,
            "-RetryDelaySeconds", "0"
        };

        if (maxAttempts is { } attempts)
        {
            args.AddRange(["-MaxAttempts", attempts.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        return await cmd.ExecuteAsync([.. args]);
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private sealed class FlakyDownloadServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly int _failingResponses;
        private readonly int? _failureStatusCode;
        private readonly long? _retryAfterSeconds;
        private readonly List<TimeSpan> _requestTimes = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _requestCount;

        /// <param name="failingResponses">Number of initial requests that fail.</param>
        /// <param name="failureStatusCode">HTTP status for failing requests, or null to reset the connection mid-body.</param>
        /// <param name="retryAfterSeconds">Optional Retry-After header sent with failing HTTP responses.</param>
        public FlakyDownloadServer(int failingResponses, int? failureStatusCode, long? retryAfterSeconds = null)
        {
            _failingResponses = failingResponses;
            _failureStatusCode = failureStatusCode;
            _retryAfterSeconds = retryAfterSeconds;
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public IReadOnlyList<TimeSpan> RequestTimes
        {
            get
            {
                lock (_requestTimes)
                {
                    return [.. _requestTimes];
                }
            }
        }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public Uri Uri => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/artifact");

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    lock (_requestTimes)
                    {
                        _requestTimes.Add(_clock.Elapsed);
                    }
                    var requestNumber = Interlocked.Increment(ref _requestCount);
                    await HandleAsync(client, requestNumber);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task HandleAsync(TcpClient client, int requestNumber)
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                await stream.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false, _cts.Token);

                var failing = requestNumber <= _failingResponses;

                if (failing && _failureStatusCode is { } statusCode)
                {
                    var retryAfter = _retryAfterSeconds is { } seconds ? $"Retry-After: {seconds}\r\n" : "";
                    var errorResponse = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusCode} Error\r\n{retryAfter}Content-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(errorResponse, _cts.Token);
                    return;
                }

                var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {s_payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _cts.Token);

                if (failing)
                {
                    await stream.WriteAsync(s_payload.AsMemory(0, 5_000), _cts.Token);
                    // Abort the socket before TcpClient disposal can gracefully shut down its stream.
                    client.Client.Close(0);
                    return;
                }

                await stream.WriteAsync(s_payload, _cts.Token);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _acceptLoop.GetAwaiter().GetResult();
            _cts.Dispose();
        }
    }
}
