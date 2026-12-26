// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class HideWslcTests(ITestOutputHelper output) : IDisposable
{
    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create(output);

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task HidesEveryWslcOnPath()
    {
        var first = CreateWslc("first");
        var second = CreateWslc("second");

        var result = await RunScript(Path.GetDirectoryName(first)!, Path.GetDirectoryName(second)!);

        result.EnsureSuccessful();
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(first + ".hidden"));
        Assert.True(File.Exists(second + ".hidden"));
        Assert.Equal($"Hid {first}.{Environment.NewLine}Hid {second}.", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task WarnsAndHidesRemainingWslcWhenOneCannotBeRenamed()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "Root can rename files in a read-only directory.");

        var path = CreateWslc("locked");
        var directory = Path.GetDirectoryName(path)!;
        var other = CreateWslc("other");

        // Block the rename: Windows refuses to move an open file, Unix needs a writable directory.
        using var handle = OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        try
        {
            var result = await RunScript(directory, Path.GetDirectoryName(other)!);

            result.EnsureSuccessful();
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(other));
            Assert.True(File.Exists(other + ".hidden"));
            // The rename error text comes from the OS, so match only the start of that line.
            Assert.Collection(
                result.Output.Split(Environment.NewLine),
                line => Assert.StartsWith($"Could not hide {path}: ", line),
                line => Assert.Equal($"Hid {other}.", line),
                line => Assert.StartsWith($"::warning::wslc.exe is still on PATH ({path})", line));
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SucceedsWhenWslcIsNotInstalled()
    {
        var result = await RunScript();

        result.EnsureSuccessful();
        Assert.Contains("wslc.exe is not on PATH", result.Output);
    }

    private string CreateWslc(string directoryName)
    {
        var path = Path.Combine(_workspace.Path, directoryName, "wslc.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private async Task<CommandResult> RunScript(params string[] pathDirectories)
    {
        // Set PATH inside the script host: the developer's own PATH can contain a real wslc.exe.
        var wrapper = Path.Combine(_workspace.Path, "run.ps1");
        var script = Path.Combine(RepoRoot.Path, "eng", "scripts", "hide-wslc.ps1");
        File.WriteAllText(wrapper, $"""
            $env:PATH = '{string.Join(Path.PathSeparator, pathDirectories)}'
            & '{script}'
            exit $LASTEXITCODE
            """);

        using var command = new PowerShellCommand(wrapper, output).WithTimeout(TimeSpan.FromMinutes(1));
        return await command.ExecuteAsync();
    }
}
