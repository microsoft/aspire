// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Shared helpers for the file-based test apps in this folder; each pulls this file in with
// `#:include TestSupport.cs`. Keep it free of top-level statements: the xunit.v3 package generates
// the test app's entry point.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace PrDocsCheck.Tests;

/// <summary>Locates the pr-docs-check sources relative to this file.</summary>
internal static class TestPaths
{
    /// <summary>
    /// The folder holding this file. A test app runs from a build output directory under the SDK's
    /// file-based app artifacts, so <see cref="AppContext.BaseDirectory"/> has neither the test data
    /// nor the apps; the compile-time source path does.
    /// </summary>
    public static string TestsDirectory { get; } = Path.GetDirectoryName(SourcePath())!;

    /// <summary>The pr-docs-check folder, where the apps run with their own global.json and NuGet.config.</summary>
    public static string AppDirectory { get; } = Path.GetDirectoryName(TestsDirectory)!;

    public static string TestData(string name) => Path.Combine(TestsDirectory, "TestData", name);

    private static string SourcePath([CallerFilePath] string path = "") => path;
}

/// <summary>A uniquely named temporary directory that is deleted on dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("pr-docs-check-tests-");

    public string Path => _directory.FullName;

    public string Combine(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            // git writes its object files read-only, which Windows refuses to delete.
            foreach (var file in _directory.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
            }

            _directory.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temp directory must not fail an otherwise passing test.
            TestContext.Current.TestOutputHelper?.WriteLine($"Failed to delete '{Path}': {error.Message}");
        }
    }
}

/// <summary>Synchronous <c>git</c> runner for fixture setup.</summary>
internal static class Git
{
    /// <summary>
    /// Runs <c>git</c> in <paramref name="workingDirectory"/> and returns trimmed stdout. Throws
    /// <see cref="InvalidOperationException"/> on a non-zero exit so a broken fixture fails loudly.
    /// </summary>
    public static string Run(string workingDirectory, params string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // A globally configured core.pager would otherwise hang read-style commands.
        startInfo.ArgumentList.Add("--no-pager");
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var result = Process.RunAndCaptureText(startInfo, TimeSpan.FromMinutes(2));
        if (result.ExitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({result.ExitStatus.ExitCode}): {result.StandardError}");
        }

        return result.StandardOutput.Trim();
    }
}

/// <summary>Runs a pr-docs-check file-based app the way the workflow does.</summary>
internal static class Apps
{
    /// <summary>
    /// Runs <c>dotnet run &lt;app&gt; -- &lt;args&gt;</c> from the app directory, as the workflow does
    /// with <c>env -C</c>, so the folder's global.json and NuGet.config apply. Pass absolute paths.
    /// </summary>
    public static async Task<ProcessTextOutput> RunAsync(string app, params string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        var startInfo = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = TestPaths.AppDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in (string[])["run", app, "--", .. args])
        {
            startInfo.ArgumentList.Add(arg);
        }

        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"Executing: {dotnet} {string.Join(' ', startInfo.ArgumentList)} in {startInfo.WorkingDirectory}");

        // The first run of an app may restore and build it, so allow far more than the app itself needs.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var result = await Process.RunAndCaptureTextAsync(startInfo, timeout.Token).ConfigureAwait(false);

        output?.WriteLine($"Exit code: {result.ExitStatus.ExitCode}");
        output?.WriteLine(result.StandardOutput);
        output?.WriteLine(result.StandardError);
        return result;
    }
}
