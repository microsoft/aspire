// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests.Helpers;

public class DockerBuildOutputTests
{
    [Fact]
    public async Task Read_CapturesBothStreamsWhenStderrFillsBeforeStdout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The subprocess uses /bin/sh builtins.");

        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("""printf '%4194304s' '!' >&2; printf '%s' stdout-marker; exit 23""");

        using var process = Process.Start(startInfo)!;
        var capture = Task.Run(() => DockerBuildOutput.Read(process));
        try
        {
            var (exitCode, standardOutput, standardError) = await capture.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(23, exitCode);
            Assert.Equal("stdout-marker", standardOutput);
            Assert.Equal(new string(' ', 4 * 1024 * 1024 - 1) + "!", standardError);
        }
        finally
        {
            if (!process.HasExited)
            {
                // Only shell builtins run, so killing this process also closes its pipe writers.
                process.Kill();
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (!capture.IsCompleted)
            {
                await capture.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
