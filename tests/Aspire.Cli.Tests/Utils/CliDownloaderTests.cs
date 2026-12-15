// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Utils;

public class CliDownloaderTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("unknown", null)]
    [InlineData("staging", null)]
    [InlineData("unknown", "Staging is unavailable.")]
    public async Task DownloadLatestCliAsync_WhenChannelMissingWithoutMatchingReason_ListsAvailableChannels(string channelName, string? stagingUnavailableReason)
    {
        var packagingService = new TestPackagingService
        {
            GetStagingChannelUnavailableReasonCallback = () => stagingUnavailableReason
        };
        using var handler = new MockHttpMessageHandler(new HttpResponseMessage());
        var downloader = new CliDownloader(
            new TestEnvironment(),
            new TemporaryStorage(),
            NullLogger<CliDownloader>.Instance,
            new TestInteractionService(),
            packagingService,
            new MockHttpClientFactory(handler));

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => downloader.DownloadLatestCliAsync(channelName, CancellationToken.None));

        Assert.Equal($"Unsupported channel '{channelName}'. Available channels: default", exception.Message);
        Assert.Equal(channelName, packagingService.LastRequestedChannelName);
    }

    [Theory]
    [InlineData("https://aka.ms/dotnet/9/aspire/ga/daily/aspire-cli-linux-x64.tar.gz", "the stable channel", "aspire-cli-linux-x64.tar.gz from the stable channel")]
    [InlineData("https://aka.ms/dotnet/9/aspire/daily/aspire-cli-osx-arm64.tar.gz", "the daily channel", "aspire-cli-osx-arm64.tar.gz from the daily channel")]
    [InlineData("https://aka.ms/dotnet/9/aspire/rc/daily/aspire-cli-win-x64.zip", "the staging channel", "aspire-cli-win-x64.zip from the staging channel")]
    [InlineData("https://ci.dot.net/public/aspire//13.2.0-preview.1.25366.3/aspire-cli-linux-x64-13.2.0-preview.1.25366.3.tar.gz", "the stable channel", "aspire-cli-linux-x64-13.2.0-preview.1.25366.3.tar.gz from the stable channel")]
    [InlineData("https://ci.dot.net/public-checksums/aspire/13.2.0-preview.1.25366.3/aspire-cli-linux-x64-13.2.0-preview.1.25366.3.tar.gz.sha512", "the stable channel", "aspire-cli-linux-x64-13.2.0-preview.1.25366.3.tar.gz.sha512 from the stable channel")]
    [InlineData("https://example.com/downloads/aspire-cli-linux-x64.tar.gz?sig=123", null, "aspire-cli-linux-x64.tar.gz")]
    [InlineData("not a url", "the stable channel", "not a url")]
    public void GetDownloadDescriptor_ReturnsCompactDescriptor(string url, string? source, string expectedDescriptor)
    {
        var descriptor = CliDownloader.GetDownloadDescriptor(url, source);

        Assert.Equal(expectedDescriptor, descriptor);
        Assert.DoesNotContain("dotnet", descriptor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ga/", descriptor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rc/", descriptor, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadLatestCliAsync_WhenArchiveTransferInterrupted_ThrowsHttpRequestExceptionForArchiveAndCleansUp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var interruption = new IOException("Unexpected end of stream.");
        Uri? archiveUri = null;
        var checksumRequested = false;

        using var handler = new MockHttpMessageHandler(request =>
        {
            if (IsChecksumRequest(request))
            {
                checksumRequested = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x31]) };
            }

            archiveUri = request.RequestUri!;
            return CreateInterruptedResponse(interruption);
        });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadInterruptedFormat, Path.GetFileName(archiveUri!.AbsolutePath), PackageChannelNames.Stable, "aspire update --self"),
            exception.Message);
        Assert.Same(interruption, exception.InnerException);
        Assert.False(checksumRequested);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Fact]
    public async Task DownloadLatestCliAsync_WhenChecksumTransferInterrupted_ThrowsHttpRequestExceptionForChecksumAndCleansUp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var interruption = new HttpRequestException("The response ended prematurely.", new IOException("Unexpected end of stream."));
        Uri? checksumUri = null;

        using var handler = new MockHttpMessageHandler(request =>
        {
            if (IsChecksumRequest(request))
            {
                checksumUri = request.RequestUri!;
                return CreateInterruptedResponse(interruption);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x1, 0x2, 0x3]) };
        });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadInterruptedFormat, Path.GetFileName(checksumUri!.AbsolutePath), PackageChannelNames.Stable, "aspire update --self"),
            exception.Message);
        Assert.Same(interruption, exception.InnerException);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Theory]
    [InlineData(HttpRequestError.SecureConnectionError)]
    [InlineData(HttpRequestError.ProxyTunnelError)]
    public async Task DownloadLatestCliAsync_WhenRequestSetupFails_PreservesOriginalDiagnostic(HttpRequestError requestError)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var requestFailure = new HttpRequestException(requestError, "The TLS connection or proxy tunnel failed.");
        using var handler = new MockHttpMessageHandler(requestFailure);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Same(requestFailure, exception);
        Assert.Equal("The TLS connection or proxy tunnel failed.", exception.Message);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Fact]
    public async Task DownloadLatestCliAsync_WhenResponseEndsBeforeHeaders_ReportsInterruptedDownload()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var requestFailure = new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        Uri? archiveUri = null;
        using var handler = new MockHttpMessageHandler(request =>
        {
            archiveUri = request.RequestUri!;
            throw requestFailure;
        });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadInterruptedFormat, Path.GetFileName(archiveUri!.AbsolutePath), PackageChannelNames.Stable, "aspire update --self"),
            exception.Message);
        Assert.Same(requestFailure, exception.InnerException);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Fact]
    public async Task DownloadLatestCliAsync_WhenHttpIoResponseEndsBeforeHeaders_ReportsInterruptedDownload()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var requestFailure = new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        Uri? archiveUri = null;
        using var handler = new MockHttpMessageHandler(request =>
        {
            archiveUri = request.RequestUri!;
            throw requestFailure;
        });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadInterruptedFormat, Path.GetFileName(archiveUri!.AbsolutePath), PackageChannelNames.Stable, "aspire update --self"),
            exception.Message);
        Assert.Same(requestFailure, exception.InnerException);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Fact]
    public async Task CopyResponseBodyAsync_WhenDestinationWriteFails_PropagatesIOException()
    {
        var writeFailure = new IOException("There is not enough space on the disk.");
        using var content = new ByteArrayContent([0x1, 0x2, 0x3]);
        using var destination = new FaultingWriteStream(writeFailure);

        var exception = await Assert.ThrowsAsync<IOException>(() => CliDownloader.CopyResponseBodyAsync(
            content, destination, "aspire-cli-win-x64.zip", PackageChannelNames.Stable, TestContext.Current.CancellationToken));

        Assert.Same(writeFailure, exception);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadLatestCliAsync_WhenArchiveTransferTimesOut_ThrowsTimeoutExceptionAndCleansUp(bool headersReceived)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        var timeout = new OperationCanceledException("The transfer timed out.");
        Uri? archiveUri = null;

        using var handler = new MockHttpMessageHandler(request =>
        {
            archiveUri = request.RequestUri!;
            if (!headersReceived)
            {
                throw timeout;
            }

            return CreateInterruptedResponse(timeout);
        });

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, CancellationToken.None));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadTimedOutFormat, Path.GetFileName(archiveUri!.AbsolutePath), PackageChannelNames.Stable, 600, "aspire update --self"),
            exception.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadLatestCliAsync_WhenResponseHeadersTimeOut_ReportsHttpClientTimeoutAndCleansUp(bool timeoutOnChecksum)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        const int httpClientTimeoutSeconds = 1;
        var httpClientTimeout = TimeSpan.FromSeconds(httpClientTimeoutSeconds);
        using var testCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testCancellation.CancelAfter(TimeSpan.FromSeconds(30));

        var stalledResponse = new TaskCompletionSource<HttpResponseMessage>();
        Uri? timedOutUri = null;
        using var handler = new MockHttpMessageHandler((request, cancellationToken) =>
        {
            if (timeoutOnChecksum && !IsChecksumRequest(request))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x1, 0x2, 0x3]) });
            }

            timedOutUri = request.RequestUri!;
            return stalledResponse.Task.WaitAsync(cancellationToken);
        });

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => CreateDownloader(temporaryStorage, handler, httpClientTimeout).DownloadLatestCliAsync(PackageChannelNames.Stable, testCancellation.Token));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadTimedOutFormat, Path.GetFileName(timedOutUri!.AbsolutePath), PackageChannelNames.Stable, httpClientTimeoutSeconds, "aspire update --self"),
            exception.Message);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    [Fact]
    public async Task DownloadLatestCliAsync_WhenCallerCancelsDuringArchiveTransfer_PropagatesCancellationAndCleansUp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var temporaryStorage = new RecordingTemporaryStorage(workspace.WorkspaceRoot.FullName);
        using var cancellation = new CancellationTokenSource();

        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.False(IsChecksumRequest(request), "The checksum must not be requested after the caller cancels the archive transfer.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancelOnReadStream(cancellation)) };
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateDownloader(temporaryStorage, handler).DownloadLatestCliAsync(PackageChannelNames.Stable, cancellation.Token));

        Assert.True(cancellation.IsCancellationRequested);
        AssertTemporaryDirectoriesCleanedUp(temporaryStorage);
    }

    private static CliDownloader CreateDownloader(ITemporaryStorage temporaryStorage, HttpMessageHandler handler, TimeSpan? httpClientTimeout = null)
    {
        var channel = new PackageChannel(
            PackageChannelNames.Stable,
            PackageChannelQuality.Stable,
            mappings: null,
            nuGetPackageCache: null!,
            features: new TestFeatures(),
            NullLogger.Instance,
            cliDownloadBaseUrl: "https://example.test/aspire");
        var packagingService = new TestPackagingService
        {
            GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([channel])
        };

        return new CliDownloader(
            new TestEnvironment(),
            temporaryStorage,
            NullLogger<CliDownloader>.Instance,
            new TestInteractionService(),
            packagingService,
            new MockHttpClientFactory(handler) { Timeout = httpClientTimeout });
    }

    private static bool IsChecksumRequest(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath.EndsWith(".sha512", StringComparison.Ordinal);

    private static HttpResponseMessage CreateInterruptedResponse(Exception exception)
        => new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptingReadStream(new byte[1024], exception)) };

    private static void AssertTemporaryDirectoriesCleanedUp(RecordingTemporaryStorage temporaryStorage)
    {
        Assert.NotEmpty(temporaryStorage.CreatedDirectories);
        foreach (var directory in temporaryStorage.CreatedDirectories)
        {
            Assert.False(Directory.Exists(directory), $"Temporary directory '{directory}' was not cleaned up.");
        }
    }

    private sealed class FaultingWriteStream(IOException exception) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(exception);
    }

    private sealed class InterruptingReadStream(byte[] partialContent, Exception exception) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => partialContent.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= partialContent.Length)
            {
                throw exception;
            }

            var count = Math.Min(buffer.Length, partialContent.Length - _position);
            partialContent.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Observe caller cancellation so a cancelled transfer is not reported as an interruption.
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return ValueTask.FromResult(Read(buffer.Span));
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromException<int>(new OperationCanceledException(cancellation.Token));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
