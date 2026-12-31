// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Git;

/// <summary>
/// Provides Git repository operations.
/// </summary>
/// <param name="executionContext">The CLI execution context providing the working directory.</param>
/// <param name="environment">The environment abstraction for OS detection.</param>
/// <param name="logger">The logger for diagnostic output.</param>
/// <param name="profilingTelemetry">The profiling telemetry service.</param>
internal sealed class GitRepository(CliExecutionContext executionContext, IEnvironment environment, ILogger<GitRepository> logger, ProfilingTelemetry profilingTelemetry) : IGitRepository
{
    /// <inheritdoc />
    public async Task<DirectoryInfo?> GetRootAsync(CancellationToken cancellationToken)
    {
        logger.LogDebug("Searching for Git repository root from working directory: {WorkingDirectory}", executionContext.WorkingDirectory.FullName);

        try
        {
            var startInfo = CreateGitStartInfo(executionContext.WorkingDirectory, ["rev-parse", "--show-toplevel"]);

            using var activity = profilingTelemetry.StartGitCommand("rev-parse", startInfo.FileName, startInfo.ArgumentList, executionContext.WorkingDirectory);
            var result = await RunGitAsync(startInfo, activity, cancellationToken).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                activity.SetError($"git rev-parse exited with code {result.ExitCode}.");
                logger.LogDebug("Git command returned non-zero exit code {ExitCode}: {Error}", result.ExitCode, result.StandardError?.Trim());
                return null;
            }

            if (result.StandardOutput is null)
            {
                return null;
            }

            var rootPath = result.StandardOutput.Trim();

            if (string.IsNullOrEmpty(rootPath))
            {
                logger.LogDebug("Git command returned empty output");
                return null;
            }

            var directoryInfo = new DirectoryInfo(rootPath);
            if (directoryInfo.Exists)
            {
                logger.LogDebug("Found Git repository root: {GitRoot}", directoryInfo.FullName);
                return directoryInfo;
            }

            logger.LogDebug("Git repository root path does not exist: {GitRoot}", rootPath);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Missing git is not fatal for callers. Ambient discovery treats null as
            // "git acceleration unavailable" and falls back to the filesystem walker.
            logger.LogDebug(ex, "Git is not installed or not found in PATH");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>?> GetIncludedFilesAsync(DirectoryInfo searchRoot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(searchRoot);

        if (!searchRoot.Exists)
        {
            logger.LogDebug("Search root does not exist: {SearchRoot}", searchRoot.FullName);
            return null;
        }

        logger.LogDebug("Listing git-included files under: {SearchRoot}", searchRoot.FullName);

        try
        {
            // -z separates entries with NUL so paths containing newlines or spaces are unambiguous.
            // --cached: tracked files. --others: untracked files. --exclude-standard: respect .gitignore,
            // .git/info/exclude, and the user's global excludesfile. Submodule contents are not enumerated.
            var startInfo = CreateGitStartInfo(searchRoot, ["ls-files", "--cached", "--others", "--exclude-standard", "-z"]);

            using var activity = profilingTelemetry.StartGitCommand("ls-files", startInfo.FileName, startInfo.ArgumentList, searchRoot);
            var result = await RunGitAsync(startInfo, activity, cancellationToken).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                activity.SetError($"git ls-files exited with code {result.ExitCode}.");
                logger.LogDebug("git ls-files returned non-zero exit code {ExitCode} from {SearchRoot}: {Error}", result.ExitCode, searchRoot.FullName, result.StandardError?.Trim());
                return null;
            }

            if (result.StandardOutput is null)
            {
                return null;
            }

            var pathComparer = environment.IsWindows() || environment.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var includedFiles = new HashSet<string>(pathComparer);

            var rootFullName = searchRoot.FullName;

            // `git ls-files -z` emits NUL-delimited paths relative to searchRoot, for example:
            // `src/AppHost/AppHost.csproj\0playground/apphost.ts\0`. Git always uses '/' as the
            // separator in this output, and the trailing NUL produces an empty split entry.
            foreach (var rawPath in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var relativePath = Path.DirectorySeparatorChar == '/'
                    ? rawPath
                    : rawPath.Replace('/', Path.DirectorySeparatorChar);

                var absolutePath = Path.GetFullPath(Path.Combine(rootFullName, relativePath));
                includedFiles.Add(absolutePath);
            }

            logger.LogDebug("git ls-files returned {Count} files under {SearchRoot}", includedFiles.Count, searchRoot.FullName);
            return includedFiles;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Missing git is not fatal for callers. Ambient discovery treats null as
            // "git acceleration unavailable" and falls back to the filesystem walker.
            logger.LogDebug(ex, "Git is not installed or not found in PATH");
            return null;
        }
    }

    private static ProcessStartInfo CreateGitStartInfo(DirectoryInfo workingDirectory, string[] arguments) =>
        new("git", arguments)
        {
            WorkingDirectory = workingDirectory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

    private async Task<(int ExitCode, string? StandardOutput, string? StandardError)> RunGitAsync(
        ProcessStartInfo startInfo, ProfilingTelemetry.ActivityScope activity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Git can block on Windows if it inherits the MCP stdin pipe while the server is reading it.
        // https://github.com/microsoft/aspire/issues/21877
        using var standardInput = File.OpenNullHandle();
        startInfo.StandardInputHandle = standardInput;

        // Let git finish scanning the repository. Only bound the drain after exit, when
        // an inherited pipe can stay open even though git will never write again.
        var result = await ProcessCaptureRunner.RunAsync(
            startInfo,
            Timeout.InfiniteTimeSpan,
            (process, token) =>
            {
                activity.SetProcessId(process.Id);
                return CaptureOutputAsync(process, token);
            },
            static () => (StandardOutput: (string?)null, StandardError: (string?)null),
            logger,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var (standardOutput, standardError) = result.Capture;
        if (standardOutput is not null)
        {
            logger.LogDebug("Git stdout: {Output}", standardOutput.TrimEndLine());
        }
        else if (result.ExitCode == 0)
        {
            const string message = "Git exited successfully but its stdout was incomplete.";
            logger.LogDebug(message);
            activity.SetError(message);
        }

        if (standardError is not null)
        {
            logger.LogDebug("Git stderr: {Output}", standardError.TrimEndLine());
        }

        activity.SetProcessExitCode(result.ExitCode);
        activity.SetGitOutputLengths(standardOutput?.Length, standardError?.Length);
        return (result.ExitCode, standardOutput, standardError);
    }

    private async Task<(string? StandardOutput, string? StandardError)> CaptureOutputAsync(Process process, CancellationToken cancellationToken)
    {
        var stdout = ReadToEndAsync(process.StandardOutput, "stdout", cancellationToken);
        var stderr = ReadToEndAsync(process.StandardError, "stderr", cancellationToken);
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Once the drain expires, use only streams that actually reached EOF. A
            // valid NUL-terminated prefix on stdout still isn't a complete file list.
        }

        return (stdout.IsCompletedSuccessfully ? stdout.Result : null, stderr.IsCompletedSuccessfully ? stderr.Result : null);
    }

    private async Task<string?> ReadToEndAsync(StreamReader reader, string streamName, CancellationToken cancellationToken)
    {
        try
        {
            // Keep the reader owned by its read task: closing a synchronous Windows
            // pipe while a read is pending can block the command again.
            using (reader)
            using (var buffer = new MemoryStream())
            {
                // Decode the raw bytes so an initial U+FEFF in a path is not stripped.
                await reader.BaseStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                return reader.CurrentEncoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Could not read Git {Stream}.", streamName);
            return null;
        }
    }
}
