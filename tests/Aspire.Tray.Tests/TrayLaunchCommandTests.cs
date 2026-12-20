// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;
using Aspire.Tray.Tests.Helpers;
using Microsoft.DotNet.RemoteExecutor;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayLaunchCommandTests
{
    [TestMethod]
    [DataRow("mac", false)]
    [DataRow("mac", true)]
    [DataRow("windows", false)]
    [DataRow("windows", true)]
    [DataRow("linux", false)]
    [DataRow("linux", true)]
    public void DetachedLaunchPreservesOptionalBundleLeaseHandoff(string platform, bool leased)
    {
        if (platform == "linux" && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Linux.");
        }
        using var bundle = new TestTrayBundle();
        File.WriteAllText(Path.Combine(bundle.Root, "tray", "aspire-tray.exe"), "");
        File.WriteAllText(Path.Combine(bundle.Root, "tray", "aspire-tray"), "");
        var remoteOptions = new RemoteInvokeOptions();
        if (leased)
        {
            remoteOptions.StartInfo.Environment[BundleDiscovery.BundleVersionDirectoryEnvVar] = bundle.Root;
        }
        else
        {
            remoteOptions.StartInfo.Environment.Remove(BundleDiscovery.BundleVersionDirectoryEnvVar);
        }

        using (var remote = RemoteExecutor.Invoke(static (cliPath, root, platform, leasedValue) =>
        {
            var leased = bool.Parse(leasedValue);
            var options = TrayOptions.Parse(["--cli", cliPath, "--bundle-root", root]);
            var start = platform switch
            {
                "windows" => TrayLaunchCommand.CreateWindowsStartInfo(options),
                "linux" when OperatingSystem.IsLinux() => LinuxTrayRuntime.CreateStartInfo(options),
                "mac" => TrayLaunchCommand.CreateStartInfo(options),
                _ => throw new PlatformNotSupportedException()
            };

            start.Environment.TryGetValue(BundleDiscovery.BundleVersionDirectoryEnvVar, out var inheritedVersionDirectory);
            Assert.AreEqual(leased ? root : null, inheritedVersionDirectory);
            using var guiLease = BundleVersionLease.TryAcquireFromEnvironment("tray", "tray");
            using (var helperLease = BundleVersionLease.TryAcquireFromEnvironment("tray-launcher", "tray start"))
            {
                Assert.AreEqual(leased, helperLease is not null);
                Assert.AreEqual(leased, guiLease is not null);
                Assert.AreEqual(leased, BundleVersionLease.HasActiveLease(root));
            }
            Assert.AreEqual(leased, BundleVersionLease.HasActiveLease(root));
        }, bundle.CliPath, bundle.Root, platform, leased.ToString(), remoteOptions))
        {
        }

        Assert.IsFalse(BundleVersionLease.HasActiveLease(bundle.Root));
        Assert.IsFalse(Directory.Exists(Path.Combine(bundle.Root, BundleVersionLease.LeasesDirectoryName)));
    }

    [TestMethod]
    public void DetachedLaunchGetsExactBundleAndCliPathsWithoutShellQuoting()
    {
        using var bundle = new TestTrayBundle();
        var options = TrayOptions.Parse(["--cli", bundle.CliPath, "--bundle-root", bundle.Root]);

        var start = TrayLaunchCommand.CreateStartInfo(options);

        Assert.AreEqual(Path.Combine(bundle.AppPath, "Contents", "MacOS", "aspire-tray"), start.FileName);
        Assert.IsFalse(start.UseShellExecute);
        Assert.IsFalse(start.RedirectStandardOutput);
        Assert.IsFalse(start.RedirectStandardError);
        Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), start.WorkingDirectory);
        Assert.AreSequenceEqual(new[]
        {
            "--cli", bundle.CliPath, "--bundle-root", bundle.Root
        }, start.ArgumentList);
    }

    [TestMethod]
    public void MissingPackagedExecutableDoesNotFallBackToPath()
    {
        using var bundle = new TestTrayBundle();
        File.Delete(Path.Combine(bundle.AppPath, "Contents", "MacOS", "aspire-tray"));

        Assert.ThrowsExactly<FileNotFoundException>(() => TrayLaunchCommand.CreateStartInfo(
            new(bundle.CliPath, null, bundle.Root, null)));
    }

    [TestMethod]
    public void MissingAppMetadataIsRejected()
    {
        using var bundle = new TestTrayBundle();
        File.Delete(Path.Combine(bundle.AppPath, "Contents", "Info.plist"));

        Assert.ThrowsExactly<FileNotFoundException>(() => TrayLaunchCommand.CreateStartInfo(
            new(bundle.CliPath, null, bundle.Root, null)));
    }

    [TestMethod]
    public void ForegroundDevelopmentLaunchDoesNotRequireABundle()
    {
        using var bundle = new TestTrayBundle();
        Assert.AreEqual(new(bundle.CliPath, null, null, null), TrayOptions.Parse(["--cli", bundle.CliPath]));
    }

    [TestMethod]
    [DataRow("--bundle-root", "relative")]
    [DataRow("--bundle-root", "")]
    [DataRow("--unknown", "value")]
    public void InvalidLaunchOptionsAreRejected(string option, string value)
    {
        using var bundle = new TestTrayBundle();
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse(["--cli", bundle.CliPath, option, value]));
    }

    [TestMethod]
    public void SmokeCannotUseARealBundleLease()
    {
        using var bundle = new TestTrayBundle();
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse([
            "--cli", bundle.CliPath, "--bundle-root", bundle.Root, "--smoke-seconds", "20"]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InteractiveSmokeCanPrecedeOrFollowTheDuration(bool interactiveFirst)
    {
        using var bundle = new TestTrayBundle();
        var options = TrayOptions.Parse(interactiveFirst
            ? ["--cli", bundle.CliPath, "--smoke-interactive", "--smoke-seconds", "120"]
            : ["--cli", bundle.CliPath, "--smoke-seconds", "120", "--smoke-interactive"]);

        Assert.IsTrue(options.InteractiveSmoke);
        Assert.AreEqual(120, options.SmokeSeconds);
        Assert.IsNull(options.BundleRoot);
        Assert.IsNull(options.StartupCliPath);
    }

    [TestMethod]
    public void SmokeIsNotInteractiveUnlessRequested()
    {
        using var bundle = new TestTrayBundle();
        Assert.IsFalse(TrayOptions.Parse(["--cli", bundle.CliPath]).InteractiveSmoke);
        Assert.IsFalse(TrayOptions.Parse(["--cli", bundle.CliPath, "--smoke-seconds", "1"]).InteractiveSmoke);
    }

    [TestMethod]
    public void InteractiveSmokeRequiresADurationAndCannotBeRepeated()
    {
        using var bundle = new TestTrayBundle();
        Assert.AreEqual("Interactive smoke requires --smoke-seconds.",
            Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse(["--cli", bundle.CliPath, "--smoke-interactive"])).Message);
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse([
            "--cli", bundle.CliPath, "--smoke-seconds", "120", "--smoke-interactive", "--smoke-interactive"]));
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse([
            "--cli", bundle.CliPath, "--bundle-root", bundle.Root, "--smoke-seconds", "120", "--smoke-interactive"]));
    }
}
