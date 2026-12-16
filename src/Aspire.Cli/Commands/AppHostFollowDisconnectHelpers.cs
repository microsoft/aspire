// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

/// <summary>
/// Reports AppHost connections that close while a command is talking to the AppHost.
/// </summary>
internal static class AppHostFollowDisconnectHelpers
{
    /// <summary>
    /// Determines whether the AppHost process has exited.
    /// </summary>
    internal static bool HasAppHostExited(IAppHostAuxiliaryBackchannel connection)
    {
        if (connection.AppHostInfo?.ProcessId is not int pid)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Gets the message that describes why the AppHost connection ended.
    /// </summary>
    internal static string GetStatusMessage(IAppHostAuxiliaryBackchannel connection)
    {
        return HasAppHostExited(connection)
            ? InteractionServiceStrings.AppHostShutDown
            : InteractionServiceStrings.AppHostConnectionLostGeneric;
    }

    /// <summary>
    /// Logs a closed AppHost connection and gets the message that describes why it ended.
    /// </summary>
    /// <remarks>
    /// The AppHost can stop at any time, for example from another terminal, so a closed connection is an expected
    /// outcome rather than a CLI failure. It is logged locally at debug level and never recorded as error telemetry.
    /// <paramref name="operation"/> describes what the CLI was doing and completes "AppHost connection closed while ...".
    /// </remarks>
    internal static string LogAndGetStatusMessage(ILogger logger, Exception ex, IAppHostAuxiliaryBackchannel connection, string operation)
    {
        logger.LogDebug(ex, "AppHost connection closed while {Operation}.", operation);
        return GetStatusMessage(connection);
    }

    /// <summary>
    /// Writes the follow termination message to stderr.
    /// </summary>
    internal static void WriteStatusMessage(IInteractionService interactionService, IAppHostAuxiliaryBackchannel connection)
    {
        interactionService.DisplayRawText(GetStatusMessage(connection), ConsoleOutput.Error);
    }

    /// <summary>
    /// Logs a closed AppHost connection and writes the message that describes it to stderr.
    /// </summary>
    /// <remarks>
    /// Writing to stderr keeps structured output on stdout parseable.
    /// </remarks>
    internal static void LogAndWriteStatusMessage(IInteractionService interactionService, ILogger logger, Exception ex, IAppHostAuxiliaryBackchannel connection, string operation)
    {
        interactionService.DisplayRawText(LogAndGetStatusMessage(logger, ex, connection, operation), ConsoleOutput.Error);
    }
}
