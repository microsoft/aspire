// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>Runs a pr-docs-check file-based app the way the workflow does.</summary>
internal static class PrDocsCheckApps
{
    public static string SourceDirectory => Path.Combine(RepoRoot.Path, ".github", "workflows", "pr-docs-check");

    /// <summary>
    /// Runs <c>dotnet run &lt;app&gt; -- &lt;args&gt;</c> from the app directory, as the workflow does
    /// with <c>env -C</c>, so the folder's global.json and NuGet.config apply. Pass absolute paths.
    /// </summary>
    public static Task<ProcessResult> RunAsync(ITestOutputHelper output, string app, params string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        return TestProcessRunner.RunAsync(output, dotnet, ["run", app, "--", .. args], SourceDirectory);
    }
}
