// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
#if ASPIRE_HOSTING_CORE
using Aspire.Shared;
#endif
using Microsoft.Extensions.Logging;

#if ASPIRE_HOSTING_CORE
namespace Aspire.Hosting.Internal;
#else
namespace Aspire.Shared;
#endif

/// <summary>
/// Launch, output, input, and cancellation behavior for a child process.
/// </summary>
/// <remarks>
/// Hosts can derive host-specific option records; <c>IChildProcessFactory</c> implementations
/// only read the members declared here. Use <c>with</c> expressions to layer settings without
/// mutating an instance another caller may still hold.
/// </remarks>
internal record ChildProcessOptions
{
    /// <summary>
    /// Gets the clock used for output-drain and termination deadlines.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public TimeSpan OutputDrainIdleTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the output idle window granted after the caller cancels a wait, or after disposal stops a
    /// child that is still running. Null uses <see cref="OutputDrainIdleTimeout"/>; <see cref="TimeSpan.Zero"/>
    /// stops reading output immediately, for callers that discard output once canceled.
    /// </summary>
    public TimeSpan? CanceledOutputDrainIdleTimeout { get; init; }

    public TimeSpan TerminationTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Begins the caller's graceful window, or returns null to terminate immediately.
    /// </summary>
    public Func<CancellationToken?>? BeginGracefulShutdown { get; init; }
    public Func<int, CancellationToken, Task>? RequestGracefulShutdownAsync { get; init; }

    /// <summary>
    /// Receives each standard output line. Cannot be combined with <see cref="StandardOutputDataCallback"/>.
    /// </summary>
    public Action<string>? StandardOutputCallback { get; init; }

    /// <summary>
    /// Receives each standard error line. Cannot be combined with <see cref="StandardErrorDataCallback"/>.
    /// </summary>
    public Action<string>? StandardErrorCallback { get; init; }

    /// <summary>
    /// Receives standard output exactly as written, in unframed chunks. The span is only valid during
    /// the call. Cannot be combined with <see cref="StandardOutputCallback"/>.
    /// </summary>
    public Action<ReadOnlySpan<byte>>? StandardOutputDataCallback { get; init; }

    /// <summary>
    /// Receives standard error exactly as written, in unframed chunks. The span is only valid during
    /// the call. Cannot be combined with <see cref="StandardErrorCallback"/>.
    /// </summary>
    public Action<ReadOnlySpan<byte>>? StandardErrorDataCallback { get; init; }

    /// <summary>
    /// Limits total decoded stdout characters. When set, no stdout line is forwarded until EOF
    /// confirms it fits; exceeding the limit makes <see cref="IChildProcess.HasDrainedOutput"/> false.
    /// Cannot be combined with <see cref="StandardOutputDataCallback"/>.
    /// </summary>
    public int? StandardOutputCharacterLimit { get; init; }

    /// <summary>
    /// Drains stderr without decoding, logging, or forwarding it. Cannot be combined with
    /// <see cref="StandardErrorCallback"/> or <see cref="StandardErrorDataCallback"/>.
    /// </summary>
    public bool DiscardStandardError { get; init; }

    /// <summary>
    /// Gets exact bytes to write to standard input before closing it, or null to give the child an
    /// empty standard input.
    /// </summary>
    /// <remarks>
    /// Delivery is best effort unless <see cref="RequireStandardInputWrite"/> is enabled.
    /// </remarks>
    public ReadOnlyMemory<byte>? StandardInput { get; init; }

    /// <summary>
    /// Reports an incomplete standard input write as an I/O error when the child otherwise succeeds.
    /// This does not guarantee that the child consumed the bytes written to the pipe.
    /// </summary>
    public bool RequireStandardInputWrite { get; init; }

    /// <summary>
    /// Gets variables applied after <see cref="EnvironmentVariableFilter"/> removes inherited variables.
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }

    /// <summary>
    /// Gets a predicate for variable names to remove from the start environment before
    /// <see cref="EnvironmentVariables"/> is applied.
    /// </summary>
    public Func<string, bool>? EnvironmentVariableFilter { get; init; }

    /// <summary>
    /// Gets the logger for process lifecycle diagnostics, or null to use the factory's logger.
    /// </summary>
    public ILogger? Logger { get; init; }

    /// <summary>
    /// Gets the index of the first argument that must not be logged verbatim, for command lines
    /// without a <c>--</c> separator marking forwarded user input.
    /// </summary>
    public int? RedactedArgumentStartIndex { get; init; }

    public ChildProcessLifetime Lifetime { get; init; }

    /// <summary>
    /// Binds the child to its owner's lifetime. Selects <see cref="ChildProcessLifetime.OwnedTree"/>
    /// unless <see cref="Lifetime"/> is <see cref="ChildProcessLifetime.AppHost"/>, which instead
    /// uses the Windows kill-on-close job so DCP can break away to finish cleanup.
    /// </summary>
    public bool KillOnParentExit { get; init; }

    /// <summary>
    /// Gives the child its own hidden console on Windows so a console control event can target it
    /// without also signalling the launcher. Requires .NET 11.
    /// </summary>
    public bool IsolateConsole { get; init; }

    public string? CompletionPath { get; init; }
    /// <summary>
    /// Allocates the completion-marker directory for an owned tree when <see cref="CompletionPath"/> is not supplied.
    /// </summary>
    public ITemporaryStorage? TemporaryStorage { get; init; }
    public Func<ProcessStartInfo, string?, TimeSpan, ProcessStartInfo> CreateSupervisorStartInfo { get; init; } = ProcessSupervisor.CreateStartInfo;
    public bool Detached { get; init; }
    public bool KillEntireProcessTreeOnCancel { get; init; } = true;
}

/// <summary>
/// Separates caller-managed roots, contained worker trees, and DCP-owned AppHost descendants.
/// </summary>
internal enum ChildProcessLifetime
{
    CallerManaged,
    OwnedTree,
    AppHost
}
