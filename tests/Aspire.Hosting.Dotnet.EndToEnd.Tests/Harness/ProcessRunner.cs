// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// Runs processes to completion with an argument list (no shell, no quoting), an explicit environment and a timeout, and
/// records each command with its output in the test output and in the scenario log.
/// </summary>
internal sealed class ProcessRunner(TestLog log, ITestOutputHelper output)
{
    /// <summary>
    /// Runs <paramref name="fileName"/> with exactly <paramref name="environment"/>. When the process does not exit within
    /// <paramref name="timeout"/>, its process tree is ended and the result reports the timeout.
    /// </summary>
    public async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        var commandLine = FormatCommandLine(fileName, arguments);
        var sync = new Lock();
        var capturedOutput = new StringBuilder();

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        var stopwatch = Stopwatch.StartNew();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // A tool that reads standard input sees its end instead of waiting for input.
        process.StandardInput.Close();

        var timedOut = false;
        var outputHeldOpen = false;
        using (var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutSource.CancelAfter(timeout);
            try
            {
                // Also waits until both output streams are drained, so a child process that keeps them open counts as
                // still running.
                await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // If the command itself has exited, the wait timed out only because a process that it started still holds
                // its output. The kill below can miss that process: on Unix, the tree of an exited process can no longer be
                // walked, and its children have been reparented
                // (https://github.com/dotnet/runtime/blob/7d53b559c522fe3173a5ee93019a0a18b14f8f0f/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Unix.cs#L373-L383).
                // The result reports this case.
                outputHeldOpen = process.HasExited;

                // Builds and tools start child processes of their own (MSBuild nodes, for example), so the whole tree ends.
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // The process exited in the meantime.
                }

                process.WaitForExit(TimeSpan.FromSeconds(30));
                timedOut = !cancellationToken.IsCancellationRequested;
            }
        }

        stopwatch.Stop();
        var result = new ProcessResult(
            commandLine,
            workingDirectory,
            process.HasExited ? process.ExitCode : -1,
            timedOut,
            timedOut && outputHeldOpen,
            stopwatch.Elapsed,
            ReadOutput());
        log.Append(result.Describe());
        output.WriteLine(result.Describe());
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        void Append(string? line)
        {
            if (line is not null)
            {
                lock (sync)
                {
                    capturedOutput.AppendLine(line);
                }
            }
        }

        string ReadOutput()
        {
            lock (sync)
            {
                return capturedOutput.ToString();
            }
        }
    }

    // For the logs only: arguments with spaces or quotes are quoted so that the command line reads unambiguously.
    private static string FormatCommandLine(string fileName, IReadOnlyList<string> arguments) =>
        string.Join(' ', new[] { fileName }.Concat(arguments).Select(static argument =>
            argument.Length > 0 && !argument.Any(static c => char.IsWhiteSpace(c) || c == '"')
                ? argument
                : "\"" + argument.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""));
}

/// <summary>
/// The outcome of a process that <see cref="ProcessRunner"/> ran.
/// </summary>
/// <param name="CommandLine">The command line, for messages.</param>
/// <param name="WorkingDirectory">The working directory of the process.</param>
/// <param name="ExitCode">The exit code, or -1 when the process could not be ended.</param>
/// <param name="TimedOut">Whether the process was ended because it did not exit in time.</param>
/// <param name="OutputHeldOpen">Whether the timeout came after the process itself had exited, because a process that it
/// started kept its output open; that process can still be running.</param>
/// <param name="Duration">How long the process ran.</param>
/// <param name="Output">Standard output and standard error, interleaved in the order the lines arrived.</param>
internal sealed record ProcessResult(
    string CommandLine,
    string WorkingDirectory,
    int ExitCode,
    bool TimedOut,
    bool OutputHeldOpen,
    TimeSpan Duration,
    string Output)
{
    /// <summary>
    /// Gets whether the process exited by itself with exit code 0.
    /// </summary>
    public bool Succeeded => ExitCode == 0 && !TimedOut;

    /// <summary>
    /// Describes the command, its outcome and its output, for logs and assertion messages.
    /// </summary>
    public string Describe()
    {
        var duration = Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        var outcome = (TimedOut, OutputHeldOpen) switch
        {
            (true, true) => $"exited with {ExitCode}, but timed out after {duration} s because a process it started kept its output open; that process may still be running",
            (true, false) => $"timed out after {duration} s and was ended (exit code {ExitCode})",
            _ => $"exited with {ExitCode} after {duration} s",
        };
        return $"""
            > {CommandLine}
              in {WorkingDirectory}
              {outcome}
            {Output.TrimEnd()}

            """;
    }
}
