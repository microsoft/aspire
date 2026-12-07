// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Aspire.Cli.Interaction;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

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
    HttpClient httpClient,
    TimeProvider timeProvider) : ICliDownloader
{
    private const int ArchiveDownloadTimeoutSeconds = 600;
    private const int ChecksumDownloadTimeoutSeconds = 120;

    public async Task<string> DownloadLatestCliAsync(string channelName, CancellationToken cancellationToken)
    {
        var archivePath = await interactionService.ShowDynamicStatusAsync(
            string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.ResolvingUpdateChannelFormat, channelName),
            updateStatus => DownloadLatestCliAsync(channelName, updateStatus, cancellationToken),
            consoleOverride: ConsoleOutput.Error);
        interactionService.DisplaySuccess("Download completed successfully");
        return archivePath;
    }

    private async Task<string> DownloadLatestCliAsync(string channelName, Action<string> updateStatus, CancellationToken cancellationToken)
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
            var archivePath = Path.Combine(tempDir, archiveFilename);
            var checksumPath = Path.Combine(tempDir, checksumFilename);
            logger.LogDebug("Downloading archive from {Url} to {Path}", archiveUrl, archivePath);
            await DownloadFileAsync(archiveUrl, archivePath, ArchiveDownloadTimeoutSeconds, updateStatus, cancellationToken);

            logger.LogDebug("Downloading checksum from {Url} to {Path}", checksumUrl, checksumPath);
            await DownloadFileAsync(checksumUrl, checksumPath, ChecksumDownloadTimeoutSeconds, updateStatus, cancellationToken);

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

    private async Task DownloadFileAsync(string url, string outputPath, int timeoutSeconds, Action<string> updateStatus, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var label = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.DownloadingCliFileFormat, GetDownloadDescriptor(url));
        updateStatus(label);
        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();

        await using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
        var totalBytes = response.Content.Headers.ContentLength;
        var buffer = new byte[64 * 1024];
        var start = timeProvider.GetTimestamp();
        var lastReport = start;
        long downloaded = 0;
        long lastReportedBytes = -1;

        int count;
        while ((count = await source.ReadAsync(buffer, cts.Token)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, count), cts.Token);
            downloaded += count;
            var now = timeProvider.GetTimestamp();
            // The same updates reach redirected logs and the IDE. Bound their frequency independently of chunk size.
            if (timeProvider.GetElapsedTime(lastReport, now) >= TimeSpan.FromSeconds(2))
            {
                Report(now);
                lastReport = now;
                lastReportedBytes = downloaded;
            }
        }

        if (downloaded != lastReportedBytes)
        {
            Report(timeProvider.GetTimestamp());
        }

        void Report(long now)
        {
            var size = FormatHelpers.FormatFileSize(downloaded);
            if (totalBytes is { } total)
            {
                var percentage = total == 0 ? 100 : (int)(100d * downloaded / total);
                size = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.DownloadSizeAndPercentageFormat,
                    size, FormatHelpers.FormatFileSize(total), percentage);
            }

            var elapsed = timeProvider.GetElapsedTime(start, now);
            var text = $"{label}  {size}";
            if (elapsed >= TimeSpan.FromSeconds(1))
            {
                var rate = FormatHelpers.FormatFileSize((long)(downloaded / elapsed.TotalSeconds));
                text = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.DownloadRateFormat, text, rate);
            }
            updateStatus(text);
        }
    }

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
