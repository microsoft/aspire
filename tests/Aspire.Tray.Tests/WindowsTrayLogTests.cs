// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsTrayLogTests
{
    public static bool SupportsWindows => OperatingSystem.IsWindows();

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows no-follow file handles.")]
    [SupportedOSPlatform("windows")]
    public void CreatesMissingDirectoriesAndAppendsWithoutTruncating()
    {
        using var directory = new TestTrayStateDirectory();
        var path = Path.Combine(directory.UserProfilePath, "Aspire", "Tray");
        using (var first = WindowsTrayLog.OpenLog(path))
        {
            first.Write(Encoding.UTF8.GetBytes("first\n"));
        }
        using (var second = WindowsTrayLog.OpenLog(path))
        {
            second.Position = 0;
            second.Write(Encoding.UTF8.GetBytes("second\n"));
        }

        Assert.AreEqual("first\nsecond\n", File.ReadAllText(Path.Combine(path, "aspire-tray.log")));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows junctions.")]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [SupportedOSPlatform("windows")]
    public async Task JunctionAtAnyAncestorIsRejectedWithoutWritingTheTarget(int depth)
    {
        using var directory = new TestTrayStateDirectory();
        string[] components = ["profile", "Aspire", "Tray"];
        var root = Directory.CreateDirectory(directory.UserProfilePath).FullName;
        var target = Directory.CreateDirectory(directory.LegacyDirectory).FullName;
        var link = root;
        for (var i = 0; i <= depth; i++)
        {
            link = Path.Combine(link, components[i]);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var targetLogDirectory = target;
        for (var i = depth + 1; i < components.Length; i++)
        {
            targetLogDirectory = Path.Combine(targetLogDirectory, components[i]);
        }
        Directory.CreateDirectory(targetLogDirectory);
        var sentinel = Path.Combine(targetLogDirectory, "aspire-tray.log");
        File.WriteAllText(sentinel, "untouched");
        var result = await TestNativeCommand.RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d", "/c", "mklink", "/J", link, target);
        Assert.IsTrue(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
        try
        {
            Assert.ThrowsExactly<IOException>(() => WindowsTrayLog.OpenLog(Path.Combine(root, Path.Combine(components))));
            Assert.AreEqual("untouched", File.ReadAllText(sentinel));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows file symbolic links.")]
    [SupportedOSPlatform("windows")]
    public void SymbolicLinkLogIsRejectedWithoutWritingTheTarget()
    {
        using var directory = new TestTrayStateDirectory();
        var path = Directory.CreateDirectory(directory.UserProfilePath).FullName;
        var target = directory.CreateAppHost("target.txt");
        File.WriteAllText(target, "untouched");
        File.CreateSymbolicLink(Path.Combine(path, "aspire-tray.log"), target);

        Assert.ThrowsExactly<IOException>(() => WindowsTrayLog.OpenLog(path));
        Assert.AreEqual("untouched", File.ReadAllText(target));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows hard links.")]
    [SupportedOSPlatform("windows")]
    public async Task HardLinkLogIsRejectedWithoutWritingTheTarget()
    {
        using var directory = new TestTrayStateDirectory();
        var path = Directory.CreateDirectory(directory.UserProfilePath).FullName;
        var target = directory.CreateAppHost("target.txt");
        File.WriteAllText(target, "untouched");
        var result = await TestNativeCommand.RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d", "/c", "mklink", "/H", Path.Combine(path, "aspire-tray.log"), target);
        Assert.IsTrue(result.ExitCode == 0, $"{result.Output}\n{result.Error}");

        Assert.ThrowsExactly<IOException>(() => WindowsTrayLog.OpenLog(path));
        Assert.AreEqual("untouched", File.ReadAllText(target));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows directory sharing locks.")]
    [SupportedOSPlatform("windows")]
    public void AncestorCannotBeRenamedWhileItIsBeingValidated()
    {
        using var directory = new TestTrayStateDirectory();
        var path = Directory.CreateDirectory(directory.UserProfilePath).FullName;
        using (var handle = WindowsTrayLog.OpenDirectory(path))
        {
            Assert.ThrowsExactly<IOException>(() => Directory.Move(path, directory.LegacyDirectory));
        }

        Directory.Move(path, directory.LegacyDirectory);
        Assert.IsTrue(Directory.Exists(directory.LegacyDirectory));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows directory sharing locks.")]
    [SupportedOSPlatform("windows")]
    public void AncestorCannotBeOpenedForReparseMutationWhileItIsBeingValidated()
    {
        using var directory = new TestTrayStateDirectory();
        var path = Directory.CreateDirectory(directory.UserProfilePath).FullName;
        using (var handle = WindowsTrayLog.OpenDirectory(path))
        {
            using var mutation = TestWindowsFileInterop.OpenDirectoryForReparseMutation(path);
            var error = Marshal.GetLastPInvokeError();
            Assert.IsTrue(mutation.IsInvalid);
            Assert.AreEqual(32, error); // ERROR_SHARING_VIOLATION, not a permission failure.
        }

        using var allowed = TestWindowsFileInterop.OpenDirectoryForReparseMutation(path);
        Assert.IsFalse(allowed.IsInvalid);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayLogTests), nameof(SupportsWindows), IgnoreMessage = "Uses Windows file sharing locks.")]
    [SupportedOSPlatform("windows")]
    public void OpenLogCannotBeReplacedAndContinuesWritingToItsValidatedFile()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.UserProfilePath;
        var log = Path.Combine(path, "aspire-tray.log");
        using (var stream = WindowsTrayLog.OpenLog(path))
        {
            Assert.ThrowsExactly<IOException>(() => File.Move(log, Path.Combine(path, "old.log")));
            stream.Write(Encoding.UTF8.GetBytes("original file\n"));
        }

        Assert.AreEqual("original file\n", File.ReadAllText(log));
    }
}
