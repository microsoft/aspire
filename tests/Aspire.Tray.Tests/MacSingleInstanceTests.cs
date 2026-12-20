// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;

namespace Aspire.Tray.Tests;

[TestClass]
public class MacSingleInstanceTests
{
    public static bool SupportsMac => OperatingSystem.IsMacOS();

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(MacSingleInstanceTests), nameof(SupportsMac), IgnoreMessage = "The state directory is macOS-specific.")]
    [SupportedOSPlatform("macos")]
    public void ControlEndpointUsesTheUserProfileRuntimeDirectory()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".aspire", "tray", "runtime");
        Assert.AreEqual(directory, SingleInstance.DirectoryPath);
        Assert.AreEqual(Path.Combine(directory, "control-v1.sock"), SingleInstance.ActivationPipeName);
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "Aspire", "Tray"), SingleInstance.LegacyStateDirectoryPath);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(MacSingleInstanceTests), nameof(SupportsMac), IgnoreMessage = "The lock uses Darwin flock.")]
    [DataRow(false)]
    [DataRow(true)]
    [SupportedOSPlatform("macos")]
    public void StateDirectoryIsOwnerOnlyBeforeAcquiringLock(bool directoryExists)
    {
        var parent = Directory.CreateTempSubdirectory("aspire-tray-permissions-");
        try
        {
            var directory = Path.Combine(parent.FullName, "state");
            if (directoryExists)
            {
                Directory.CreateDirectory(directory);
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            using var lease = SingleInstance.TryAcquire(directory);
            Assert.IsNotNull(lease);
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }
}
