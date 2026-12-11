// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Exceptions;

/// <summary>
/// Identifies the CLI self-update file whose transfer failed.
/// </summary>
internal enum CliDownloadTransfer
{
    /// <summary>
    /// The CLI archive that contains the executable.
    /// </summary>
    Archive,

    /// <summary>
    /// The checksum file used to validate the archive.
    /// </summary>
    Checksum,
}

/// <summary>
/// Describes a failed CLI self-update transfer so the failure can be attributed to the
/// archive or the checksum instead of surfacing as a generic self-update error.
/// </summary>
internal sealed class CliDownloadException : Exception
{
    public CliDownloadException(
        CliDownloadTransfer transfer,
        string fileName,
        string channelName,
        string failureDescription,
        Exception innerException)
        : base(CreateMessage(transfer, fileName, channelName, failureDescription), innerException)
    {
        Transfer = transfer;
        FileName = fileName;
        ChannelName = channelName;
    }

    /// <summary>
    /// Gets the self-update file whose transfer failed.
    /// </summary>
    public CliDownloadTransfer Transfer { get; }

    /// <summary>
    /// Gets the file name of the transfer that failed.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the channel the CLI was being updated from.
    /// </summary>
    public string ChannelName { get; }

    private static string CreateMessage(CliDownloadTransfer transfer, string fileName, string channelName, string failureDescription)
    {
        var transferDescription = transfer is CliDownloadTransfer.Archive ? "archive" : "checksum";
        return $"The download of the Aspire CLI {transferDescription} '{fileName}' from the {channelName} channel {failureDescription}. The installed CLI was not changed. Check your network connection and retry 'aspire update --self'.";
    }
}
