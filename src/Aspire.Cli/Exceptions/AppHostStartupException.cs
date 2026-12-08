// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Exceptions;

/// <summary>
/// Identifies the phase in which an AppHost failed before the CLI connected to its backchannel.
/// </summary>
internal enum AppHostStartupPhase
{
    /// <summary>The AppHost (or the AppHost server for guest languages) could not be built or prepared.</summary>
    Build,

    /// <summary>The AppHost's dependencies could not be installed or restored.</summary>
    DependencyInstall,

    /// <summary>The AppHost process exited before the backchannel handshake completed.</summary>
    ProcessExited,

    /// <summary>The AppHost did not open its backchannel before the connection timeout elapsed.</summary>
    ConnectionTimeout,
}

/// <summary>
/// Signals that an AppHost failed before the CLI established its backchannel connection.
/// </summary>
/// <remarks>
/// The exception message is fixed per <see cref="AppHostStartupPhase"/> because error telemetry groups
/// failures by exception type and message. Per-occurrence details such as the exit code are carried as
/// properties so each phase stays a single, low-cardinality group.
/// </remarks>
internal sealed class AppHostStartupException : Exception
{
    public AppHostStartupException(AppHostStartupPhase phase, int? exitCode, Exception? innerException)
        : base(GetMessage(phase), innerException)
    {
        Phase = phase;
        ExitCode = exitCode;
    }

    /// <summary>
    /// Gets the phase in which the AppHost failed.
    /// </summary>
    public AppHostStartupPhase Phase { get; }

    /// <summary>
    /// Gets the AppHost process exit code, when the process exited and its exit code is known.
    /// </summary>
    public int? ExitCode { get; }

    private static string GetMessage(AppHostStartupPhase phase) => phase switch
    {
        AppHostStartupPhase.Build => "The AppHost build failed.",
        AppHostStartupPhase.DependencyInstall => "The AppHost dependencies could not be installed.",
        AppHostStartupPhase.ProcessExited => "The AppHost process exited before the CLI connected to it.",
        AppHostStartupPhase.ConnectionTimeout => "Timed out waiting for the AppHost to connect to the CLI.",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null)
    };
}
