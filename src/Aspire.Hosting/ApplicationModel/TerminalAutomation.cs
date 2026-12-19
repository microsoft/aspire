// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Hex1b;
using Hex1b.Automation;

#pragma warning disable ASPIRETERMINAL001 // Internal consumer of the experimental AppHost terminal API.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// The shared implementation of <see cref="AspireTerminal"/>'s automation members.
/// </summary>
/// <remarks>
/// Every terminal Aspire exposes is ultimately a <see cref="Hex1bTerminal"/>, whether its workload runs in the
/// AppHost or in a resource's terminal host that this process is merely connected to as a peer. Only the way
/// that terminal is obtained differs, so the automation semantics — cancellation layering, exception
/// translation, snapshot disposal — live here once rather than in each implementation.
/// </remarks>
internal static class TerminalAutomation
{
    /// <summary>
    /// How long the wait helpers poll for before giving up when the caller does not specify a timeout.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static Task SendTextAsync(Hex1bTerminal terminal, string text, CancellationToken cancellationToken)
        => SendInputAsync(terminal, new Hex1bTerminalInputSequenceBuilder().Type(text), cancellationToken);

    public static Task SendKeyAsync(Hex1bTerminal terminal, AspireTerminalKey key, CancellationToken cancellationToken)
        => SendInputAsync(terminal, new Hex1bTerminalInputSequenceBuilder().Key(key.Key, key.Modifiers), cancellationToken);

    private static async Task SendInputAsync(
        Hex1bTerminal terminal,
        Hex1bTerminalInputSequenceBuilder input,
        CancellationToken cancellationToken)
    {
        // Input is applied as a standalone sequence instead of through the terminal's shared
        // Hex1bTerminalAutomator. The automator records every step in an unsynchronized history list, which
        // concurrent sends from different callers would race on, and it discards the snapshot each applied
        // sequence returns. A sequence reuses the same key encoding as the automator; its failures, including
        // cancellation with the caller's token, surface unwrapped rather than as Hex1bAutomationException.
        //
        // ApplyAsync always captures a snapshot after sending. The snapshot holds a reference to every tracked
        // OSC 8 hyperlink it captured until it is disposed, so release it as soon as the input has been sent.
        using var snapshot = await input.Build().ApplyAsync(terminal, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WaitForTextAsync(
        Hex1bTerminalAutomator automator,
        string terminalId,
        string text,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        // Hex1b's wait takes a timeout but no token, so the caller's cancellation is layered on here. The
        // underlying wait keeps running until its timeout elapses; that is acceptable because it is a passive
        // screen poll with no side effects.
        var wait = automator.WaitUntilTextAsync(text, timeout ?? DefaultTimeout);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);

        var completed = await Task.WhenAny(wait, cancelled.Task).ConfigureAwait(false);
        if (completed != wait)
        {
            // The wait is abandoned rather than awaited, so nothing would observe the WaitUntilTimeoutException it
            // raises when its own timeout later elapses. An unobserved faulted task surfaces on
            // TaskScheduler.UnobservedTaskException, which is a process-wide event an AppHost may treat as fatal.
            _ = wait.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            await wait.ConfigureAwait(false);
        }
        catch (Exception ex) when (FindWaitTimeout(ex) is { } timedOut)
        {
            // Translate so callers never have to reference Hex1b to handle a timeout.
            throw new TimeoutException($"Terminal '{terminalId}' did not display the expected text within the timeout.", timedOut);
        }
    }

    /// <summary>
    /// Finds the wait timeout inside an automation failure, or <see langword="null"/> when the failure was
    /// caused by something else.
    /// </summary>
    /// <remarks>
    /// The automator reports a failed step by wrapping the step's own exception in a
    /// <see cref="Hex1bAutomationException"/> carrying the step history, so a timeout does not arrive as a bare
    /// <see cref="WaitUntilTimeoutException"/>. The chain is walked rather than unwrapped one level because the
    /// nesting depth is an implementation detail of the automator. Only a timeout is translated: any other
    /// automation failure is a real fault and keeps its original type.
    /// </remarks>
    private static WaitUntilTimeoutException? FindWaitTimeout(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WaitUntilTimeoutException timedOut)
            {
                return timedOut;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the current screen, treating a terminal that has no automator yet as an empty screen.
    /// </summary>
    /// <remarks>
    /// A terminal that has never been attached to or driven has no screen yet. Reporting empty is friendlier
    /// than starting the workload, or dialling a socket, as a side effect of a read.
    /// </remarks>
    public static string GetScreenText(Hex1bTerminalAutomator? automator)
    {
        if (automator is null)
        {
            return string.Empty;
        }

        // The snapshot holds pooled buffers, so it must be released rather than left to finalization.
        using var snapshot = automator.CreateSnapshot();
        return snapshot.GetScreenText();
    }
}
