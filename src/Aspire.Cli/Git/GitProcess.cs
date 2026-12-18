// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Cli.Git;

/// <summary>
/// Runs short, non-interactive Git queries whose output is captured.
/// </summary>
internal static class GitProcess
{
    public static ProcessStartInfo CreateStartInfo(DirectoryInfo workingDirectory, string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        // Inherited GIT_DIR, GIT_WORK_TREE, GIT_INDEX_FILE, and similar variables would make Git
        // describe a different repository than the one containing the working directory.
        GitCommandRunner.FilterEnvironment(startInfo.Environment, GitCommandMode.Captured);
        return startInfo;
    }

    public static async Task<ProcessTextOutput> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        // Git can block on Windows if it inherits a stdin pipe that the CLI host is reading,
        // such as the MCP server's input. https://github.com/microsoft/aspire/issues/21877
        using var standardInput = File.OpenNullHandle();
        startInfo.StandardInputHandle = standardInput;

        // RunAndCaptureTextAsync drains stdout and stderr concurrently and kills Git when
        // cancellationToken fires, so cancellation doesn't leave a long-running query behind.
        return await Process.RunAndCaptureTextAsync(startInfo, cancellationToken).ConfigureAwait(false);
    }
}
