// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Aspire.Cli.Interaction;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Utils;

/// <summary>
/// Handles downloading the Aspire CLI.
/// </summary>
internal interface ICliDownloader
{
    Task<string> DownloadLatestCliAsync(string channelName, CancellationToken cancellationToken);
}

internal class CliDownloader(
    IEnvironment environment,
    ITemporaryStorage temporaryStorage,
    ILogger<CliDownloader> logger,
    IInteractionService interactionService,
    IPackagingService packagingService,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider) : ICliDownloader
{
    private const int ArchiveDownloadTimeoutSeconds = 600;
    private const int ChecksumDownloadTimeoutSeconds = 120;
    private const string SelfUpdateCommand = "aspire update --self";

    public async Task<string> DownloadLatestCliAsync(string channelName, CancellationToken cancellationToken)
    {
        var archivePath = await interactionService.ShowDynamicStatusAsync(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.ResolvingUpdateChannelFormat, channelName),
            (updateStatus, showProgressBar) => DownloadLatestCliAsync(channelName, updateStatus, showProgressBar, cancellationToken),
            consoleOverride: ConsoleOutput.Error);
        interactionService.DisplaySuccess("Download completed successfully");
        return archivePath;
    }

    private async Task<string> DownloadLatestCliAsync(string channelName, UpdateStatus updateStatus, bool showProgressBar, CancellationToken cancellationToken)
    {
        var channels = await packagingService.GetChannelsAsync(cancellationToken, channelName);
        var channel = channels.FirstOrDefault(c => c.Name.Equals(channelName, StringComparisons.ChannelName));

        if (channel is null)
        {
            if (string.Equals(channelName, PackageChannelNames.Staging, StringComparisons.ChannelName)
                && packagingService.GetStagingChannelUnavailableReason() is { } stagingReason)
            {
                throw new InvalidOperationException(stagingReason);
            }

            throw new ArgumentException($"Unsupported channel '{channelName}'. Available channels: {string.Join(", ", channels.Select(c => c.Name))}");
        }

        if (string.IsNullOrEmpty(channel.CliDownloadBaseUrl))
        {
            throw new InvalidOperationException($"Channel '{channelName}' does not support CLI downloads.");
        }

        var baseUrl = channel.CliDownloadBaseUrl.TrimEnd('/');

        var runtimeIdentifier = GetDownloadRid();
        var extension = environment.IsWindows() ? "zip" : "tar.gz";
        var archiveFilename = $"aspire-cli-{runtimeIdentifier}.{extension}";
        var checksumFilename = $"{archiveFilename}.sha512";
        var archiveUrl = $"{baseUrl}/{archiveFilename}";
        var checksumUrl = $"{baseUrl}/{checksumFilename}";

        // Create temp directory for download
        var tempDir = temporaryStorage.CreateTempSubdirectory("download-").FullName;

        try
        {
            using var httpClient = httpClientFactory.CreateClient();
            var archivePath = Path.Combine(tempDir, archiveFilename);
            var checksumPath = Path.Combine(tempDir, checksumFilename);
            logger.LogDebug("Downloading archive from {Url} to {Path}", archiveUrl, archivePath);
            await DownloadFileAsync(httpClient, archiveUrl, archivePath, archiveFilename, channel.Name, ArchiveDownloadTimeoutSeconds, updateStatus, showProgressBar, cancellationToken);

            logger.LogDebug("Downloading checksum from {Url} to {Path}", checksumUrl, checksumPath);
            await DownloadFileAsync(httpClient, checksumUrl, checksumPath, checksumFilename, channel.Name, ChecksumDownloadTimeoutSeconds, updateStatus, showProgressBar, cancellationToken);

            updateStatus(UpdateCommandStrings.VerifyingCliChecksum);
            await ValidateChecksumAsync(archivePath, checksumPath, cancellationToken);
            return archivePath;
        }
        catch
        {
            // Clean up temp directory on failure
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to clean up temporary directory {TempDir}", tempDir);
            }
            throw;
        }
    }

    internal static string GetDownloadDescriptor(string url, string? source = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var fileName = Path.GetFileName(uri.AbsolutePath);

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return url;
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return fileName;
        }

        return $"{fileName} from {source}";
    }

    private string GetDownloadRid()
    {
        var os = DetectOperatingSystem();
        var arch = DetectArchitecture();
        return $"{os}-{arch}";
    }

    private string DetectOperatingSystem()
    {
        if (environment.IsWindows())
        {
            return "win";
        }
        else if (environment.IsLinux())
        {
            // Check if it's musl-based (Alpine, etc.)
            if (environment.RuntimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase))
            {
                return "linux-musl";
            }

            return "linux";
        }
        else if (environment.IsMacOS())
        {
            return "osx";
        }
        else
        {
            throw new PlatformNotSupportedException($"Unsupported operating system: {RuntimeInformation.OSDescription}");
        }
    }

    private static string DetectArchitecture()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        return arch switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException($"Unsupported architecture: {arch}")
        };
    }

    private async Task DownloadFileAsync(
        HttpClient httpClient,
        string url,
        string outputPath,
        string fileName,
        string channelName,
        int timeoutSeconds,
        UpdateStatus updateStatus,
        bool showProgressBar,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var label = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.DownloadingCliFileFormat, GetDownloadDescriptor(url));
        updateStatus(label);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller cancellation must stay cancellation: `aspire update --self` reports it as
            // cancelled instead of turning it into a failed or retryable download.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient wraps its own timeout in a TimeoutException. With ResponseHeadersRead,
            // that deadline only applies until headers arrive.
            // https://learn.microsoft.com/dotnet/api/system.net.http.httpcompletionoption#remarks
            var elapsedTimeoutSeconds = ex.InnerException is TimeoutException && httpClient.Timeout != Timeout.InfiniteTimeSpan
                ? (int)httpClient.Timeout.TotalSeconds
                : timeoutSeconds;
            throw CreateTimeoutException(fileName, channelName, elapsedTimeoutSeconds, ex);
        }
        catch (HttpIOException ex) when (ex.HttpRequestError is HttpRequestError.ResponseEnded)
        {
            throw CreateInterruptedException(fileName, channelName, ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ResponseEnded)
        {
            throw CreateInterruptedException(fileName, channelName, ex);
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();

            await using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            try
            {
                await CopyResponseBodyAsync(response.Content, fileStream, fileName, channelName, label, updateStatus, showProgressBar, timeProvider, cts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw CreateTimeoutException(fileName, channelName, timeoutSeconds, ex);
            }
        }
    }

    internal static async Task CopyResponseBodyAsync(
        HttpContent content,
        Stream destination,
        string fileName,
        string channelName,
        string label,
        UpdateStatus updateStatus,
        bool showProgressBar,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Stream source;
        try
        {
            source = await content.ReadAsStreamAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw CreateInterruptedException(fileName, channelName, ex);
        }

        var totalBytes = content.Headers.ContentLength;
        var lastReport = timeProvider.GetTimestamp();
        long downloaded = 0;
        long lastReportedBytes = -1;
        const int bufferSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await source.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw CreateInterruptedException(fileName, channelName, ex);
                }

                if (bytesRead == 0)
                {
                    break;
                }

                // Let local write failures propagate without adding network retry guidance.
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                downloaded += bytesRead;
                var now = timeProvider.GetTimestamp();
                // The same updates reach redirected logs and the IDE. Bound their frequency independently of chunk size.
                if (timeProvider.GetElapsedTime(lastReport, now) >= TimeSpan.FromSeconds(2))
                {
                    Report();
                    lastReport = now;
                    lastReportedBytes = downloaded;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (downloaded != lastReportedBytes)
        {
            Report();
        }

        void Report()
        {
            var size = FormatHelpers.FormatFileSize(downloaded);
            if (totalBytes is { } total)
            {
                var sizes = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.DownloadSizesFormat, size, FormatHelpers.FormatFileSize(total));
                if (showProgressBar)
                {
                    const int barWidth = 20;
                    var filled = downloaded >= total ? barWidth : (int)(barWidth * (double)downloaded / total);
                    var colorBar = $"[#0078d4]{new string('█', filled)}[/][#002642]{new string('█', barWidth - filled)}[/]";
                    updateStatus($"{label.EscapeMarkup()}  {colorBar} {sizes.EscapeMarkup()}", allowMarkup: true);
                }
                else
                {
                    updateStatus($"{label}  {sizes}");
                }
                return;
            }

            updateStatus($"{label}  {size}");
        }
    }

    private static HttpRequestException CreateInterruptedException(
        string fileName,
        string channelName,
        Exception innerException)
        => new(string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadInterruptedFormat, fileName, channelName, SelfUpdateCommand), innerException);

    private static TimeoutException CreateTimeoutException(
        string fileName,
        string channelName,
        int timeoutSeconds,
        Exception innerException)
        => new(string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.CliDownloadTimedOutFormat, fileName, channelName, timeoutSeconds, SelfUpdateCommand), innerException);

    private static async Task ValidateChecksumAsync(string archivePath, string checksumPath, CancellationToken cancellationToken)
    {
        var expectedChecksum = (await File.ReadAllTextAsync(checksumPath, cancellationToken)).Trim().ToLowerInvariant();

        using var sha512 = SHA512.Create();
        await using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hashBytes = await sha512.ComputeHashAsync(fileStream, cancellationToken);
        var actualChecksum = Convert.ToHexString(hashBytes).ToLowerInvariant();

        if (expectedChecksum != actualChecksum)
        {
            throw new InvalidOperationException($"Checksum validation failed. Expected: {expectedChecksum}, Actual: {actualChecksum}");
        }
    }
}
