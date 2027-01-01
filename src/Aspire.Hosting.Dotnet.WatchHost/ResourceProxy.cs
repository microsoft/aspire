// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using static Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Launches one watched service replica through the watcher's resource pipe for the <c>proxy</c> command, and relays
/// the service's output.
/// </summary>
/// <remarks>
/// <para>
/// Usage: <c>dotnet exec Aspire.Hosting.Dotnet.WatchHost.dll proxy --server &lt;pipe&gt; --entrypoint &lt;path&gt;
/// [--launch-gate &lt;file&gt;] [--working-directory &lt;directory&gt;] -- [application arguments]</c>.
/// </para>
/// <para>
/// The watcher's resource pipe protocol
/// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L87-L145"/>):
/// the proxy sends the protocol version byte <c>1</c> and the launch request (<see cref="ResourceLaunchRequest"/>) as a
/// length-prefixed UTF-8 string. The watcher answers with an acknowledgement byte, <c>1</c> when it accepts the request,
/// before it launches the service. It then sends output records until it closes the pipe: a type byte (<c>1</c>
/// standard output, <c>2</c> standard error) and the line as a length-prefixed UTF-8 string without its line break.
/// When the proxy disconnects, the watcher ends the service, so the proxy accepts lines of any length.
/// </para>
/// </remarks>
internal static class ResourceProxy
{
    private const string DiagnosticPrefix = "dotnet-watch proxy";

    private const byte ProtocolVersion = 1;
    private const byte RequestAccepted = 1;
    private const byte StandardOutputRecord = 1;
    private const byte StandardErrorRecord = 2;
    private const int CopyBufferSize = 64 * 1024;

    // A longer connect timeout would overflow the millisecond timer of CancellationTokenSource.CancelAfter.
    private const int MaxConnectTimeoutSeconds = int.MaxValue / 1000;

    private static readonly byte[] s_newLine = Encoding.UTF8.GetBytes(Environment.NewLine);

    /// <summary>
    /// Runs the <c>proxy</c> command.
    /// </summary>
    /// <param name="args">The arguments after the command name.</param>
    /// <param name="getEnvironmentVariable">Reads the proxy's environment.</param>
    /// <param name="output">Receives the service's standard output.</param>
    /// <param name="error">Receives the service's standard error and the proxy's diagnostics.</param>
    /// <param name="stopToken">Canceled when the proxy is asked to stop.</param>
    /// <returns>An exit code from <see cref="Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol"/>.</returns>
    public static async Task<int> RunAsync(
        string[] args,
        Func<string, string?> getEnvironmentVariable,
        Stream output,
        Stream error,
        CancellationToken stopToken)
    {
        if (!TryParse(args, out var options, out var parseError))
        {
            await WriteDiagnosticAsync(error, parseError).ConfigureAwait(false);
            return UsageExitCode;
        }

        string request;
        try
        {
            request = ResourceLaunchRequest.Create(options.EntryPoint, options.WorkingDirectory, options.ApplicationArguments, getEnvironmentVariable);
        }
        catch (InvalidDataException ex)
        {
            await WriteDiagnosticAsync(error, ex.Message).ConfigureAwait(false);
            return UsageExitCode;
        }

        var connectTimeoutSeconds = GetConnectTimeoutSeconds(getEnvironmentVariable(ProxyConnectTimeoutVariable));

        LaunchGate? gate = null;
        if (options.LaunchGate is { } marker)
        {
            try
            {
                gate = await LaunchGate.EnterAsync(marker, stopToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (stopToken.IsCancellationRequested)
                {
                    return StoppedExitCode;
                }

                await WriteDiagnosticAsync(error, $"could not enter the launch gate '{marker}': {ex.Message}").ConfigureAwait(false);
                return LaunchFailedExitCode;
            }
        }

        using (gate)
        {
            // The connect timeout starts only after the launch gate: a replica waits at the gate for as long as the
            // project's first launch takes, while the watcher's pipe normally exists before the proxies start.
            var pipe = new NamedPipeClientStream(".", options.Server, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using var pipeLifetime = pipe.ConfigureAwait(false);
            try
            {
                using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                connectCancellation.CancelAfter(TimeSpan.FromSeconds(connectTimeoutSeconds));
                await pipe.ConnectAsync(connectCancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (stopToken.IsCancellationRequested)
                {
                    return StoppedExitCode;
                }

                await WriteDiagnosticAsync(error, ex is OperationCanceledException
                    ? $"timed out after {connectTimeoutSeconds.ToString(CultureInfo.InvariantCulture)} s connecting to the watch server."
                    : $"could not connect to the watch server: {ex.Message}").ConfigureAwait(false);
                return LaunchFailedExitCode;
            }

            try
            {
                await pipe.WriteAsync(new[] { ProtocolVersion }, stopToken).ConfigureAwait(false);
                await WriteStringAsync(pipe, request, stopToken).ConfigureAwait(false);
                await pipe.FlushAsync(stopToken).ConfigureAwait(false);

                var acknowledgement = new byte[1];
                var answered = await pipe.ReadAsync(acknowledgement, stopToken).ConfigureAwait(false) == 1;
                if (!answered || acknowledgement[0] != RequestAccepted)
                {
                    if (stopToken.IsCancellationRequested)
                    {
                        return StoppedExitCode;
                    }

                    if (!answered)
                    {
                        // The watcher answers a protocol version that it does not support before it closes the pipe. Without
                        // an answer it exited, or could not read the request.
                        await WriteDiagnosticAsync(error, "the watch server disconnected before it answered the launch request.").ConfigureAwait(false);
                        return ServerDisconnectedExitCode;
                    }

                    await WriteDiagnosticAsync(error, $"the watch server rejected the launch request for '{options.EntryPoint}'.").ConfigureAwait(false);
                    return RequestRejectedExitCode;
                }

                var forwarding = ForwardOutputAsync(pipe, output, error, stopToken);
                if (gate is not null)
                {
                    await gate.ReleaseAfterLaunchAsync(forwarding).ConfigureAwait(false);
                }

                await forwarding.ConfigureAwait(false);
            }
            catch (Exception) when (stopToken.IsCancellationRequested)
            {
                // Disposing the pipe makes the watcher end the service.
                return StoppedExitCode;
            }
            catch (OutputWriteException ex)
            {
                await WriteDiagnosticAsync(error, $"could not write the application's output: {ex.InnerException!.Message}").ConfigureAwait(false);
                return ServerDisconnectedExitCode;
            }
            catch (Exception ex)
            {
                await WriteDiagnosticAsync(error, $"the watch server connection failed: {ex.Message}").ConfigureAwait(false);
                return ServerDisconnectedExitCode;
            }
        }

        if (stopToken.IsCancellationRequested)
        {
            return StoppedExitCode;
        }

        // While the watcher runs it keeps the pipe open across service exits and relaunches, and the pipe never carries
        // the service's exit code. The end of the stream means that the watcher exited or could not launch the service.
        await WriteDiagnosticAsync(error, "the watch server disconnected; the application's exit status is unknown.").ConfigureAwait(false);
        return ServerDisconnectedExitCode;
    }

    /// <summary>
    /// Parses the <c>proxy</c> arguments:
    /// <c>--server &lt;pipe&gt; --entrypoint &lt;path&gt; [--launch-gate &lt;file&gt;] [--working-directory &lt;directory&gt;] [-- application arguments]</c>.
    /// Every option takes a non-empty value and appears at most once; everything after <c>--</c> is passed to the
    /// application unchanged.
    /// </summary>
    internal static bool TryParse(string[] args, [NotNullWhen(true)] out Options? options, [NotNullWhen(false)] out string? error)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] applicationArguments = [];
        options = null;
        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument == ArgumentSeparator)
            {
                applicationArguments = args[(i + 1)..];
                break;
            }

            if (argument is not (ServerOption or EntryPointOption or LaunchGateOption or WorkingDirectoryOption))
            {
                error = $"unexpected argument '{argument}'.";
                return false;
            }

            if (i + 1 >= args.Length || args[i + 1].Length == 0)
            {
                error = $"{argument} requires a value.";
                return false;
            }

            if (!values.TryAdd(argument, args[++i]))
            {
                error = $"{argument} is specified more than once.";
                return false;
            }
        }

        if (!values.TryGetValue(ServerOption, out var server) || !values.TryGetValue(EntryPointOption, out var entryPoint))
        {
            error = $"{ServerOption} and {EntryPointOption} are required.";
            return false;
        }

        options = new Options(
            server,
            entryPoint,
            values.GetValueOrDefault(LaunchGateOption),
            values.GetValueOrDefault(WorkingDirectoryOption),
            applicationArguments);
        error = null;
        return true;
    }

    /// <summary>
    /// Gets the connect timeout in seconds from the value of
    /// <see cref="Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol.ProxyConnectTimeoutVariable"/>, or the default when
    /// the value is missing or not a whole number greater than zero.
    /// </summary>
    internal static int GetConnectTimeoutSeconds(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? Math.Min(seconds, MaxConnectTimeoutSeconds)
            : DefaultProxyConnectTimeoutSeconds;

    /// <summary>
    /// Writes <paramref name="value"/> as a length-prefixed UTF-8 string.
    /// </summary>
    internal static async Task WriteStringAsync(Stream stream, string value, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetBytes(value);
        var buffer = new byte[5 + text.Length];
        var length = 0;
        var remaining = (uint)text.Length;
        while (remaining > 0x7F)
        {
            buffer[length++] = (byte)(remaining | 0x80);
            remaining >>= 7;
        }

        buffer[length++] = (byte)remaining;
        text.CopyTo(buffer, length);
        await stream.WriteAsync(buffer.AsMemory(0, length + text.Length), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a length-prefixed UTF-8 string.
    /// </summary>
    internal static async Task<string> ReadStringAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[await Read7BitEncodedLengthAsync(stream, cancellationToken).ConfigureAwait(false)];
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer);
    }

    private static async Task ForwardOutputAsync(Stream pipe, Stream output, Stream error, CancellationToken cancellationToken)
    {
        var type = new byte[1];
        var buffer = new byte[CopyBufferSize];
        while (await pipe.ReadAsync(type, cancellationToken).ConfigureAwait(false) == 1)
        {
            var target = type[0] switch
            {
                StandardOutputRecord => output,
                StandardErrorRecord => error,
                var unexpected => throw new InvalidDataException($"Unexpected output record type 0x{unexpected:X2}.")
            };

            // A record holds a whole line, however long: the watcher collects each line of the service's output with
            // Process.OutputDataReceived and sends it as one record
            // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch/Process/ProcessRunner.cs#L174-L220).
            // So the proxy copies the record in pieces instead of reading it whole, which keeps its memory use bounded.
            // The bytes are already UTF-8, so they are written unchanged, followed by this platform's line break.
            var remaining = await Read7BitEncodedLengthAsync(pipe, cancellationToken).ConfigureAwait(false);
            while (remaining > 0)
            {
                var chunk = buffer.AsMemory(0, Math.Min(remaining, buffer.Length));
                await pipe.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
                await WriteOutputAsync(target, chunk, flush: false).ConfigureAwait(false);
                remaining -= chunk.Length;
            }

            await WriteOutputAsync(target, s_newLine, flush: true).ConfigureAwait(false);
        }

        // Reading the pipe throws the same exception types, so failed writes get one of their own: a full disk behind a
        // redirected output, for example, is not a problem of the watcher.
        async Task WriteOutputAsync(Stream target, ReadOnlyMemory<byte> bytes, bool flush)
        {
            try
            {
                await target.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                if (flush)
                {
                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new OutputWriteException(ex);
            }
        }
    }

    // Lengths use the 7-bit encoding of BinaryWriter.Write7BitEncodedInt, as the watcher's stream helpers do
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/HotReloadAgent.PipeRpc/StreamExtensions.cs#L84-L106):
    // seven bits per byte, least significant group first, with the high bit set on every byte but the last. For example
    // 5 is [0x05], 128 is [0x80, 0x01], and 70000 is [0xF0, 0xA2, 0x04]. A 32-bit value takes at most five bytes, and
    // the fifth carries only the four highest bits. A length is a non-negative Int32, as the watcher's reader requires
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/HotReloadAgent.PipeRpc/StreamExtensions.cs#L204-L259),
    // so its fifth byte is at most 0x07: [0xFF, 0xFF, 0xFF, 0xFF, 0x07] is Int32.MaxValue.
    private static async Task<int> Read7BitEncodedLengthAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var length = 0;
        for (var shift = 0; shift <= 28; shift += 7)
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            var value = buffer[0];
            if (shift == 28 && value > 0x07)
            {
                break;
            }

            length |= (value & 0x7F) << shift;
            if (value < 0x80)
            {
                return length;
            }
        }

        throw new InvalidDataException("The record length prefix is invalid.");
    }

    private static async Task WriteDiagnosticAsync(Stream error, string message)
    {
        try
        {
            await error.WriteAsync(Encoding.UTF8.GetBytes($"{DiagnosticPrefix}: {message}{Environment.NewLine}")).ConfigureAwait(false);
            await error.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Standard error is gone; the exit code still reports the outcome.
        }
    }

    /// <summary>
    /// The service's output could not be written to the proxy's own standard output or standard error.
    /// </summary>
    private sealed class OutputWriteException(Exception innerException) : Exception(innerException.Message, innerException);

    /// <summary>
    /// The parsed <c>proxy</c> command line.
    /// </summary>
    internal sealed record Options(
        string Server,
        string EntryPoint,
        string? LaunchGate,
        string? WorkingDirectory,
        IReadOnlyList<string> ApplicationArguments);
}
