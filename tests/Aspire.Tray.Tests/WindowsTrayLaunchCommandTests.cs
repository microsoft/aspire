// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsTrayLaunchCommandTests
{
    [TestMethod]
    public void LaunchUsesTheExactPackagedExecutableAndExplicitArguments()
    {
        using var bundle = new TestTrayBundle();
        var executable = Path.Combine(bundle.Root, "tray", "aspire-tray.exe");
        File.WriteAllText(executable, "");

        var start = TrayLaunchCommand.CreateWindowsStartInfo(new(bundle.CliPath, null, bundle.Root, null));

        Assert.AreEqual(executable, start.FileName);
        Assert.AreEqual(Path.Combine(bundle.Root, "tray"), start.WorkingDirectory);
        Assert.IsFalse(start.UseShellExecute);
        Assert.IsTrue(start.CreateNoWindow);
        Assert.IsFalse(start.RedirectStandardInput);
        Assert.IsFalse(start.RedirectStandardOutput);
        Assert.IsFalse(start.RedirectStandardError);
        Assert.AreSequenceEqual(new[] { "--cli", bundle.CliPath, "--bundle-root", bundle.Root }, start.ArgumentList);
    }

    [TestMethod]
    public void MissingWindowsPayloadProducesAnExplicitFailure()
    {
        using var bundle = new TestTrayBundle();
        var error = Assert.ThrowsExactly<FileNotFoundException>(() =>
            TrayLaunchCommand.CreateWindowsStartInfo(new(bundle.CliPath, null, bundle.Root, null)));
        Assert.AreEqual(Path.Combine(bundle.Root, "tray", "aspire-tray.exe"), error.FileName);
    }

    [TestMethod]
    public void MissingCliProducesAnExplicitFailure()
    {
        using var bundle = new TestTrayBundle();
        File.WriteAllText(Path.Combine(bundle.Root, "tray", "aspire-tray.exe"), "");
        File.Delete(bundle.CliPath);

        var error = Assert.ThrowsExactly<FileNotFoundException>(() =>
            TrayLaunchCommand.CreateWindowsStartInfo(new(bundle.CliPath, null, bundle.Root, null)));
        Assert.AreEqual(bundle.CliPath, error.FileName);
    }

    [TestMethod]
    public void DetachedLaunchRequiresABundleAndRejectsSmoke()
    {
        using var bundle = new TestTrayBundle();
        Assert.ThrowsExactly<ArgumentException>(() =>
            TrayLaunchCommand.CreateWindowsStartInfo(new(bundle.CliPath, null, null, null)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            TrayLaunchCommand.CreateWindowsStartInfo(new(bundle.CliPath, 1, bundle.Root, null)));
    }

    [TestMethod]
    [DataRow("", "\"\"")]
    [DataRow("plain", "\"plain\"")]
    [DataRow("a b", "\"a b\"")]
    [DataRow("a\tb", "\"a\tb\"")]
    [DataRow("a\"b", "\"a\\\"b\"")]
    [DataRow("a\\\"b", "\"a\\\\\\\"b\"")]
    [DataRow("C:\\a b\\", "\"C:\\a b\\\\\"")]
    [DataRow("C:\\a b\\\\", "\"C:\\a b\\\\\\\\\"")]
    [DataRow("a&b|c%PATH%", "\"a&b|c%PATH%\"")]
    public void NativeCommandLinePreservesArguments(string argument, string expected)
    {
        var start = new ProcessStartInfo(@"C:\Aspire Tray\aspire-tray.exe");
        start.ArgumentList.Add(argument);

        Assert.AreEqual("\"C:\\Aspire Tray\\aspire-tray.exe\" " + expected,
            TrayLaunchCommand.BuildWindowsCommandLine(start));
    }
}
