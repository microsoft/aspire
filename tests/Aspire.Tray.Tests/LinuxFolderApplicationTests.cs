// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.Versioning;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class LinuxFolderApplicationTests
{
    public static bool SupportsLinux => OperatingSystem.IsLinux();

    [TestMethod]
    [DataRow("code", "Visual Studio Code", "", "--")]
    [DataRow("code-insiders", "Visual Studio Code - Insiders", "", "--")]
    [DataRow("codium", "VSCodium", "", "--")]
    [DataRow("rider", "Rider", "", "")]
    [DataRow("subl", "Sublime Text", "", "--")]
    [DataRow("gnome-terminal", "GNOME Terminal", "", "--working-directory")]
    [DataRow("kgx", "GNOME Console", "", "--working-directory")]
    [DataRow("ptyxis", "Ptyxis", "--new-window", "--working-directory")]
    [DataRow("konsole", "Konsole", "", "--workdir")]
    [DataRow("xfce4-terminal", "Xfce Terminal", "", "--working-directory")]
    [DataRow("kitty", "Kitty", "", "--directory")]
    [DataRow("alacritty", "Alacritty", "", "--working-directory")]
    [DataRow("foot", "Foot", "", "--working-directory")]
    [DataRow("wezterm", "WezTerm", "start", "--cwd")]
    [DataRow("ghostty", "Ghostty", "", "--working-directory=")]
    public void DiscoveredApplicationsPassTheFolderAsData(string command, string title, string prefix, string option)
    {
        using var directory = new TestTrayStateDirectory();
        var executable = directory.CreateAppHost($"bin/{command}");
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var folder = Path.GetDirectoryName(directory.CreateAppHost("project 'quotes' & $var; %20 #/apphost.cs"))!;

        var application = Assert.ContainsSingle(LinuxFolderApplication.Discover(Path.GetDirectoryName(executable)!));
        var start = application.CreateStartInfo(folder);

        Assert.AreEqual(title, application.Title);
        Assert.AreEqual(executable, start.FileName);
        Assert.AreEqual(folder, start.WorkingDirectory);
        Assert.IsFalse(start.UseShellExecute);
        List<string> expected = [];
        if (prefix.Length > 0)
        {
            expected.Add(prefix);
        }
        if (option.EndsWith('='))
        {
            expected.Add(option + folder);
        }
        else
        {
            if (option.Length > 0)
            {
                expected.Add(option);
            }
            expected.Add(folder);
        }
        Assert.AreSequenceEqual(expected, start.ArgumentList);
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => application.CreateStartInfo(Path.Combine(folder, "missing")));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxFolderApplicationTests), nameof(SupportsLinux), IgnoreMessage = "Uses Linux executable permissions.")]
    [SupportedOSPlatform("linux")]
    public void DiscoveryIgnoresRelativeAndNonExecutableEntriesAndKeepsPathPriority()
    {
        using var directory = new TestTrayStateDirectory();
        var first = directory.CreateAppHost("first/code");
        var ignored = directory.CreateAppHost("first/konsole");
        var second = directory.CreateAppHost("second/code");
        var terminal = directory.CreateAppHost("second/konsole");
        foreach (var executable in new[] { first, second, terminal })
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        File.SetUnixFileMode(ignored, UnixFileMode.UserRead);
        var path = string.Join(Path.PathSeparator, "", ".", "relative", Path.GetDirectoryName(first), Path.GetDirectoryName(second));

        var applications = LinuxFolderApplication.Discover(path);

        Assert.AreSequenceEqual([first, terminal], applications.Select(application => application.Executable));
        Assert.IsEmpty(LinuxFolderApplication.Discover(""));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxFolderApplicationTests), nameof(SupportsLinux), IgnoreMessage = "Runs an isolated Unix executable.")]
    [SupportedOSPlatform("linux")]
    public async Task TerminalLaunchPreservesSpecialCharactersWithoutShellExpansion()
    {
        using var directory = new TestTrayStateDirectory();
        var executable = directory.CreateAppHost("bin/gnome-terminal");
        File.WriteAllText(executable, "#!/bin/sh\nprintf '%s\\n' \"$PWD\" \"$@\" > arguments.txt\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var folder = Path.GetDirectoryName(directory.CreateAppHost("project $(echo expanded); 'quotes' & %20 #/apphost.cs"))!;
        var application = Assert.ContainsSingle(LinuxFolderApplication.Discover(Path.GetDirectoryName(executable)!));

        using var process = Process.Start(application.CreateStartInfo(folder))!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);

        Assert.AreEqual(0, process.ExitCode);
        Assert.AreSequenceEqual([folder, "--working-directory", folder], File.ReadAllLines(Path.Combine(folder, "arguments.txt")));
    }
}
