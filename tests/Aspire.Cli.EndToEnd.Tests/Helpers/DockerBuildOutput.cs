// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Cli.EndToEnd.Tests.Helpers;

internal static class DockerBuildOutput
{
    internal static (int ExitCode, string StandardOutput, string StandardError) Read(Process process)
    {
        // Drain both pipes so a build blocked writing stderr can't hold stdout open indefinitely.
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        var output = Task.WhenAll(standardOutput, standardError).GetAwaiter().GetResult();
        process.WaitForExit();

        return (process.ExitCode, output[0], output[1]);
    }
}
