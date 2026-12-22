// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Diagnostics;
using System.Text;
using Aspire.Hosting.Internal;

namespace Aspire.Hosting.Dcp.Process;

internal static class ChildProcessCaptureExtensions
{
    /// <summary>
    /// Runs a process to completion and captures its UTF-8 output and error text exactly, including
    /// NUL delimiters and line endings.
    /// </summary>
    /// <param name="factory">The factory that creates the process.</param>
    /// <param name="startInfo">The command to run. The factory takes ownership.</param>
    /// <param name="standardInput">Exact bytes written to standard input before EOF, or null for an empty standard input.</param>
    /// <param name="cancellationToken">Stops the process tree and throws when canceled.</param>
    /// <remarks>
    /// A missing executable throws the <see cref="System.ComponentModel.Win32Exception"/> raised by
    /// <see cref="System.Diagnostics.Process.Start()"/>. A zero exit throws <see cref="IOException"/> when
    /// standard input was not fully written, because callers treat a zero exit's output as the result of
    /// processing that input. A nonzero exit is returned with the child's diagnostics.
    /// </remarks>
    public static async Task<ProcessCaptureResult> RunAndCaptureTextAsync(
        this IChildProcessFactory factory,
        ProcessStartInfo startInfo,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Redirected text capture is always non-interactive; hide child console windows on Windows
        // even when the caller did not set CreateNoWindow on startInfo.
        startInfo.CreateNoWindow = true;

        // Raw callbacks rather than line callbacks: line framing would drop the distinction
        // between "\n", "\r\n", and a missing final newline, which callers parse exactly.
        // Each stream has its own pump, so each buffer has a single writer.
        var output = new ArrayBufferWriter<byte>();
        var error = new ArrayBufferWriter<byte>();
        int exitCode;
        var process = factory.Create(startInfo, new ChildProcessOptions
        {
            StandardOutputDataCallback = data => output.Write(data),
            StandardErrorDataCallback = data => error.Write(data),
            StandardInput = standardInput,
            // Callers hash and parse what the child produced from this input, so a successful exit
            // that left input unwritten did not do the requested work.
            RequireStandardInputWrite = true,
            // Canceled captures throw without returning output, so a descendant holding an inherited
            // pipe (for example a Git filter's background job) must not delay cancellation.
            CanceledOutputDrainIdleTimeout = TimeSpan.Zero
        });
        await using (process.ConfigureAwait(false))
        {
            if (!await process.StartAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Failed to start process '{startInfo.FileName}'.");
            }

            exitCode = await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }

        // WaitForExitAsync swallows cancellation that arrives during post-exit output draining and
        // returns exitCode with partial buffers, so recheck after disposal before returning output.
        cancellationToken.ThrowIfCancellationRequested();

        // HasDrainedOutput is intentionally not required. It is false when a descendant (for example a
        // Git clean filter's background job) holds an inherited pipe past the drain budget, but the
        // child cannot exit with output still unwritten, so its output is already complete by then.

        // Read the buffers only after disposal. WaitForExitAsync stops waiting for output after the
        // drain budget when a descendant keeps an inherited pipe open, but the pumps keep calling
        // back until disposal stops them.
        return new(exitCode, Encoding.UTF8.GetString(output.WrittenSpan), Encoding.UTF8.GetString(error.WrittenSpan));
    }
}
