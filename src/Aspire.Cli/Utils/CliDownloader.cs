// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Aspire.Cli.Interaction;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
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
    IHttpClientFactory httpClientFactory) : ICliDownloader
{
    private const int ArchiveDownloadTimeoutSeconds = 600;
    private const int ChecksumDownloadTimeoutSeconds = 120;
    private const string SelfUpdateCommand = "aspire update --self";

    public async Task<string> DownloadLatestCliAsync(string channelName, CancellationToken cancellationToken)
    {
        // Get the channel information from PackagingService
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
            var archiveDescriptor = GetDownloadDescriptor(archiveUrl, $"the {channel.Name} channel");

            _ = await interactionService.ShowStatusAsync($"Downloading {archiveDescriptor}", async () =>
            {
                logger.LogDebug("Downloading archive from {Url} to {Path}", archiveUrl, archivePath);
                await DownloadFileAsync(httpClient, archiveUrl, archivePath, archiveFilename, channel.Name, ArchiveDownloadTimeoutSeconds, cancellationToken);

                logger.LogDebug("Downloading checksum from {Url} to {Path}", checksumUrl, checksumPath);
                await DownloadFileAsync(httpClient, checksumUrl, checksumPath, checksumFilename, channel.Name, ChecksumDownloadTimeoutSeconds, cancellationToken);

                return 0; // Return dummy value for ShowStatusAsync
            });

            // Validate checksum
            interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, "Validating downloaded file...");
            await ValidateChecksumAsync(archivePath, checksumPath, cancellationToken);

            interactionService.DisplaySuccess("Download completed successfully");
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

    private static async Task DownloadFileAsync(
        HttpClient httpClient,
        string url,
        string outputPath,
        string fileName,
        string channelName,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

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
                await CopyResponseBodyAsync(response.Content, fileStream, fileName, channelName, cts.Token);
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

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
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
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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
