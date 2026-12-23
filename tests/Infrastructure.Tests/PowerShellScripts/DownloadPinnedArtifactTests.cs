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
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 2, failureStatusCode: null);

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
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 3, failureStatusCode: null);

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
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 1, failureStatusCode: statusCode);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task HonorsRetryAfterHeader()
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 1, failureStatusCode: 429, retryAfterDelays: [2]);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.True(
            server.RequestTimes[1] - server.RequestTimes[0] >= TimeSpan.FromSeconds(1.8),
            $"Retried after {server.RequestTimes[1] - server.RequestTimes[0]}, expected to wait for Retry-After.");
    }

    [Theory]
    [InlineData(121, 121)]
    [InlineData(301, 301)]
    [InlineData(1, 1)]
    [RequiresTools(["pwsh"])]
    public async Task SchedulesRateLimitRetryWithExpectedDelay(long retryAfterSeconds, int expectedDelay)
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 1, failureStatusCode: 429, retryAfterDelays: [retryAfterSeconds]);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3, retryDelaySeconds: 5, recordSleep: true);

        result.EnsureSuccessful();
        Assert.Equal(2, server.RequestCount);
        Assert.Equal(s_payload, await File.ReadAllBytesAsync(outFile));
        Assert.Contains($"Requested sleep: {expectedDelay} seconds", result.Output);
    }

    [Theory]
    [InlineData(3_000_000, "The 3000000s retry delay does not fit in the remaining retry budget")]
    [InlineData(99_999_999_999, "Retry-After delay outside the supported numeric range")]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryEarlyWhenRetryAfterCannotBeHonored(long retryAfterSeconds, string expectedDiagnostic)
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 1, failureStatusCode: 429, retryAfterDelays: [retryAfterSeconds]);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3, recordSleep: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Contains(expectedDiagnostic, result.Output);
        Assert.Contains("Response status code does not indicate success: 429 (Error)", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task RetryAfterUsesRemainingBudgetAcrossAttempts()
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 2, failureStatusCode: 429, retryAfterDelays: [3, 18]);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 3, retryBudgetSeconds: 20);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(2, server.RequestCount);
        Assert.Contains("The 18s retry delay does not fit in the remaining retry budget", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsAfterDefaultAttemptLimitWhenConnectionKeepsResetting()
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: int.MaxValue, failureStatusCode: null);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: null);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(4, server.RequestCount);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryWhenServerReturnsNotFound()
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: int.MaxValue, failureStatusCode: 404);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 4);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryWhenDestinationDirectoryIsMissing()
    {
        var outFile = Path.Combine(_workspace.Path, "missing", "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 0, failureStatusCode: null);

        var result = await RunScript(server, outFile, Sha256(s_payload), maxAttempts: 4);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Contains("Could not find a part of the path", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task DoesNotRetryWhenChecksumDoesNotMatch()
    {
        var outFile = Path.Combine(_workspace.Path, "artifact.vsix");
        using var server = new FlakyDownloadServer(outFile, failingResponses: 0, failureStatusCode: null);
        var wrongSha256 = new string('0', 64);

        var result = await RunScript(server, outFile, wrongSha256, maxAttempts: 4);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(1, server.RequestCount);
        Assert.Contains("Checksum verification failed", result.Output);
    }

    private async Task<CommandResult> RunScript(
        FlakyDownloadServer server, string outFile, string expectedSha256, int? maxAttempts,
        int retryBudgetSeconds = 75 * 60, int retryDelaySeconds = 0, bool recordSleep = false)
    {
        var entryScript = _scriptPath;
        if (recordSleep)
        {
            entryScript = Path.Combine(_workspace.Path, "RecordSleep.ps1");
            await File.WriteAllTextAsync(entryScript, """
                param($Uri, $OutFile, $ExpectedSha256, $RetryDeadlineUnixSeconds, $RetryDelaySeconds, $MaxAttempts)

                function Start-Sleep {
                  param([double] $Seconds)
                  Write-Host "Requested sleep: $Seconds seconds"
                }

                & $env:PINNED_ARTIFACT_SCRIPT @PSBoundParameters
                """);
        }

        using var cmd = new PowerShellCommand(entryScript, _output)
            .WithTimeout(TimeSpan.FromMinutes(2));
        if (recordSleep)
        {
            cmd.WithEnvironmentVariable("PINNED_ARTIFACT_SCRIPT", _scriptPath);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(retryBudgetSeconds);
        var args = new List<string>
        {
            "-Uri", $"\"{server.Uri}\"",
            "-OutFile", $"\"{outFile}\"",
            "-ExpectedSha256", expectedSha256,
            "-RetryDeadlineUnixSeconds", deadline.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-RetryDelaySeconds", retryDelaySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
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
        private readonly string _outFile;
        private readonly int _failingResponses;
        private readonly int? _failureStatusCode;
        private readonly long[]? _retryAfterDelays;
        private readonly List<TimeSpan> _requestTimes = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _requestCount;

        /// <param name="outFile">Output file to watch for proof the client has started reading the body.</param>
        /// <param name="failingResponses">Number of initial requests that fail.</param>
        /// <param name="failureStatusCode">HTTP status for failing requests, or null to reset the connection mid-body.</param>
        /// <param name="retryAfterDelays">Optional Retry-After delays in seconds, one for each failing response.</param>
        public FlakyDownloadServer(string outFile, int failingResponses, int? failureStatusCode, long[]? retryAfterDelays = null)
        {
            _outFile = outFile;
            _failingResponses = failingResponses;
            _failureStatusCode = failureStatusCode;
            _retryAfterDelays = retryAfterDelays;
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
                    var retryAfter = _retryAfterDelays is { } delays ? $"Retry-After: {delays[requestNumber - 1]}\r\n" : "";
                    var errorResponse = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusCode} Error\r\n{retryAfter}Content-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(errorResponse, _cts.Token);
                    return;
                }

                var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {s_payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _cts.Token);

                if (failing)
                {
                    // Send enough to flush the client's file buffer, then wait for a real write.
                    // A completed socket write alone does not prove the client consumed the body.
                    await stream.WriteAsync(s_payload.AsMemory(0, 64_000), _cts.Token);
                    using var bodyWriteTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    bodyWriteTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    while (new FileInfo(_outFile) is not { Exists: true, Length: > 0 })
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(20), bodyWriteTimeout.Token);
                        }
                        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                        {
                            throw new TimeoutException("The client did not write any response body to its output file before the reset.");
                        }
                    }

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
