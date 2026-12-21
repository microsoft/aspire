// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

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
            new MockHttpClientFactory(handler),
            TimeProvider.System);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => downloader.DownloadLatestCliAsync(channelName, CancellationToken.None));

        Assert.Equal($"Unsupported channel '{channelName}'. Available channels: default", exception.Message);
        Assert.Equal(channelName, packagingService.LastRequestedChannelName);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    public async Task DownloadLatestCliAsync_ReportsBothFilesAndValidatesChecksum(bool hasContentLength, bool slowTransfer, bool supportsStyledStatus)
    {
        var bytes = slowTransfer ? new byte[256 * 1024] : "archive contents"u8.ToArray();
        var checksum = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA512.HashData(bytes)));
        var interaction = new TestInteractionService { SupportsStyledStatus = supportsStyledStatus };
        using var handler = new MockHttpMessageHandler(async (request, cancellationToken) =>
        {
            var data = request.RequestUri!.AbsolutePath.EndsWith(".sha512", StringComparison.Ordinal) ? checksum : bytes;
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
            await pipe.Writer.WriteAsync(data, cancellationToken);
            await pipe.Writer.CompleteAsync();
            var content = new StreamContent(pipe.Reader.AsStream());
            content.Headers.ContentLength = hasContentLength ? data.Length : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var downloader = new CliDownloader(new TestEnvironment(), new TemporaryStorage(),
            NullLogger<CliDownloader>.Instance, interaction, CreatePackagingService(), new MockHttpClientFactory(handler), new FakeTimeProvider { AutoAdvanceAmount = slowTransfer ? TimeSpan.FromSeconds(1) : TimeSpan.Zero });

        var archive = await downloader.DownloadLatestCliAsync("stable", TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken));
            var label = $"Downloading {Path.GetFileName(archive)}";
            List<string> expected = ["Resolving update channel stable...", label];
            if (slowTransfer)
            {
                var half = FormatHelpers.FormatFileSize(bytes.Length / 2);
                var total = FormatHelpers.FormatFileSize(bytes.Length);
                expected.Add($"{label}  {half} / {total}");
                expected.Add($"{label}  {total} / {total}");
            }
            else
            {
                expected.Add($"{label}  {FormatProgress("16 B")}");
            }
            expected.Add($"{label}.sha512");
            expected.Add($"{label}.sha512  {FormatProgress("128 B")}");
            expected.Add("Verifying CLI archive checksum...");
            Assert.Equal(expected, interaction.DynamicStatusTexts);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(archive)!, recursive: true);
        }

        string FormatProgress(string size) => (hasContentLength, supportsStyledStatus) switch
        {
            (true, true) => $"[#0078d4]{new string('█', 20)}[/][#002642][/] {size} / {size}",
            (true, false) => $"{size} / {size}",
            _ => size
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadLatestCliAsync_FailedOrCancelledDownloadRemovesPartialFiles(bool cancelTransfer)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var storage = new PrivateTemporaryStorage(workspace.Path, new ConfigurationBuilder().Build());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var interaction = new TestInteractionService();
        if (cancelTransfer)
        {
            var half = FormatHelpers.FormatFileSize(128 * 1024);
            var total = FormatHelpers.FormatFileSize(256 * 1024);
            interaction.ShowDynamicStatusCallback = text =>
            {
                if (text.EndsWith($"  {half} / {total}", StringComparison.Ordinal))
                {
                    cancellation.Cancel();
                }
            };
        }

        var requests = 0;
        using var handler = new MockHttpMessageHandler((request, _) =>
        {
            requests++;
            HttpContent content = request.RequestUri!.AbsolutePath.EndsWith(".sha512", StringComparison.Ordinal)
                ? new StringContent(new string('0', 128))
                : new ByteArrayContent(new byte[256 * 1024]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        var downloader = new CliDownloader(new TestEnvironment(), storage, NullLogger<CliDownloader>.Instance,
            interaction, CreatePackagingService(), new MockHttpClientFactory(handler), new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(1) });

        if (cancelTransfer)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadLatestCliAsync("stable", cancellation.Token));
            Assert.Equal(1, requests);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadLatestCliAsync("stable", cancellation.Token));
            Assert.StartsWith("Checksum validation failed.", failure.Message);
            Assert.Equal(2, requests);
        }

        Assert.Empty(interaction.DisplayedSuccess);
        Assert.Empty(Directory.EnumerateFileSystemEntries(storage.GetTempPath()));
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

    private static TestPackagingService CreatePackagingService()
    {
        var channel = new PackageChannel("stable", PackageChannelQuality.Stable, [], new FakeNuGetPackageCache(),
            new TestFeatures(), NullLogger.Instance, cliDownloadBaseUrl: "https://example.test/downloads");
        return new TestPackagingService
        {
            GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([channel])
        };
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
            content, destination, "aspire-cli-win-x64.zip", PackageChannelNames.Stable, "Downloading", (_, _) => { }, showProgressBar: false, TimeProvider.System, TestContext.Current.CancellationToken));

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
        return new CliDownloader(
            new TestEnvironment(),
            temporaryStorage,
            NullLogger<CliDownloader>.Instance,
            new TestInteractionService(),
            CreatePackagingService(),
            new MockHttpClientFactory(handler) { Timeout = httpClientTimeout },
            TimeProvider.System);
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
