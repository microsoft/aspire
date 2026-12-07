// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aspire.Cli.Packaging;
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
        using var client = new HttpClient();
        var downloader = new CliDownloader(new TestEnvironment(), new TemporaryStorage(), NullLogger<CliDownloader>.Instance, new TestInteractionService(), packagingService, client, TimeProvider.System);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => downloader.DownloadLatestCliAsync(channelName, CancellationToken.None));

        Assert.Equal($"Unsupported channel '{channelName}'. Available channels: default", exception.Message);
        Assert.Equal(channelName, packagingService.LastRequestedChannelName);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DownloadLatestCliAsync_ReportsBothFilesAndValidatesChecksum(bool hasContentLength, bool slowTransfer)
    {
        var bytes = slowTransfer ? new byte[256 * 1024] : "archive contents"u8.ToArray();
        var checksum = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA512.HashData(bytes)));
        var interaction = new TestInteractionService();
        using var client = new HttpClient(new MockHttpMessageHandler(async (request, cancellationToken) =>
        {
            var data = request.RequestUri!.AbsolutePath.EndsWith(".sha512", StringComparison.Ordinal) ? checksum : bytes;
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
            await pipe.Writer.WriteAsync(data, cancellationToken);
            await pipe.Writer.CompleteAsync();
            var content = new StreamContent(pipe.Reader.AsStream());
            content.Headers.ContentLength = hasContentLength ? data.Length : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var downloader = new CliDownloader(new TestEnvironment(), new TemporaryStorage(),
            NullLogger<CliDownloader>.Instance, interaction, CreatePackagingService(), client, new FakeTimeProvider { AutoAdvanceAmount = slowTransfer ? TimeSpan.FromSeconds(1) : TimeSpan.Zero });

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
                var rate = FormatHelpers.FormatFileSize(64 * 1024);
                expected.Add($"{label}  {half} / {total} (50%) ({rate}/s)");
                expected.Add($"{label}  {total} / {total} (100%) ({rate}/s)");
            }
            else
            {
                expected.Add(hasContentLength ? $"{label}  16 B / 16 B (100%)" : $"{label}  16 B");
            }
            expected.Add($"{label}.sha512");
            var checksumProgress = hasContentLength ? "128 B / 128 B (100%)" : "128 B";
            expected.Add($"{label}.sha512  {checksumProgress}" + (slowTransfer ? " (64 B/s)" : string.Empty));
            expected.Add("Verifying CLI archive checksum...");
            Assert.Equal(expected, interaction.DynamicStatusTexts);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(archive)!, recursive: true);
        }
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
            interaction.ShowDynamicStatusCallback = text =>
            {
                if (text.Contains("(50%)", StringComparison.Ordinal))
                {
                    cancellation.Cancel();
                }
            };
        }

        var requests = 0;
        using var client = new HttpClient(new MockHttpMessageHandler((request, _) =>
        {
            requests++;
            HttpContent content = request.RequestUri!.AbsolutePath.EndsWith(".sha512", StringComparison.Ordinal)
                ? new StringContent(new string('0', 128))
                : new ByteArrayContent(new byte[256 * 1024]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var downloader = new CliDownloader(new TestEnvironment(), storage, NullLogger<CliDownloader>.Instance,
            interaction, CreatePackagingService(), client, new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(1) });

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
}
