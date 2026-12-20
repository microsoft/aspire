// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayStartupOptionsTests
{
    public static bool SupportsMac => OperatingSystem.IsMacOS();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StartupEntryIsForwardedWithoutReplacingTheBackend(bool windows)
    {
        using var bundle = new TestTrayBundle();
        File.WriteAllText(Path.Combine(bundle.Root, "tray", "aspire-tray.exe"), "");
        var startup = Path.Combine(bundle.Root, "installed & stable CLI");
        var options = TrayOptions.Parse(["--cli", bundle.CliPath, "--bundle-root", bundle.Root, "--startup-cli", startup]);
        Assert.AreEqual(bundle.CliPath, options.CliPath);
        Assert.AreEqual(startup, options.StartupCliPath);

        var start = windows ? TrayLaunchCommand.CreateWindowsStartInfo(options)
            : TrayLaunchCommand.CreateStartInfo(options);
        var expected = new[] { "--cli", bundle.CliPath, "--bundle-root", bundle.Root, "--startup-cli", startup };
        Assert.AreSequenceEqual(expected, start.ArgumentList);
    }

    [TestMethod]
    public void StartupEntryIsOptionalButCannotBeRelativeDuplicatedOrUsedBySmoke()
    {
        using var bundle = new TestTrayBundle();
        Assert.IsNull(TrayOptions.Parse(["--cli", bundle.CliPath]).StartupCliPath);
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse(["--cli", bundle.CliPath, "--startup-cli", "relative"]));
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse([
            "--cli", bundle.CliPath, "--startup-cli", bundle.CliPath, "--startup-cli", bundle.CliPath]));
        Assert.ThrowsExactly<ArgumentException>(() => TrayOptions.Parse([
            "--cli", bundle.CliPath, "--startup-cli", bundle.CliPath, "--smoke-seconds", "1"]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingManagedOrUntrustedCliCannotBeEnabled(bool windows)
    {
        using var installation = new TestTrayStartupInstallation();
        var options = installation.Options(windows);
        Assert.IsNull(TrayStartupEntry.GetUnavailableReason(options, true, windows, linux: false));
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options, false, windows, linux: false));
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options with { StartupCliPath = null }, true, windows, linux: false));
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options with { BundleRoot = null }, true, windows, linux: false));
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options with { SmokeSeconds = 1 }, true, windows, linux: false));

        File.WriteAllText(Path.ChangeExtension(options.CliPath, ".runtimeconfig.json"), "{}");
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options, true, windows, linux: false));
        File.Delete(options.CliPath);
        Assert.IsNotNull(TrayStartupEntry.GetUnavailableReason(options, true, windows, linux: false));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StartupCliInsideTheVersionedPayloadIsRejected(bool windows)
    {
        using var installation = new TestTrayStartupInstallation();
        var options = installation.Options(windows);
        var cli = Path.Combine(installation.BundleRoot, "aspire");
        File.Copy(options.CliPath, cli);

        Assert.AreEqual("Launch at sign-in cannot use a CLI inside an extracted version bundle.",
            TrayStartupEntry.GetUnavailableReason(options with { CliPath = cli, StartupCliPath = cli }, true, windows, linux: false));
    }

    [TestMethod]
    [DataRow("node_modules")]
    [DataRow(".store")]
    public void ExplicitStartupEntriesCannotPointIntoPackageVersionStores(string store)
    {
        using var installation = new TestTrayStartupInstallation();
        var cli = Path.Combine(installation.Root, store, "aspire", "1.0.0", "aspire");
        Directory.CreateDirectory(Path.GetDirectoryName(cli)!);
        File.Copy(installation.MacCli, cli);
        var options = installation.Options(windows: false) with { CliPath = cli, StartupCliPath = cli };

        Assert.AreEqual(TrayStartupEntry.Unavailable, TrayStartupEntry.GetUnavailableReason(options, true, false, linux: false));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(TrayStartupOptionsTests), nameof(SupportsMac), IgnoreMessage = "Symlinks are checked on macOS.")]
    public void StableSymlinksArePreservedButCannotHideAVersionedPayload()
    {
        using var installation = new TestTrayStartupInstallation();
        var options = installation.Options(windows: false);
        var link = Path.Combine(installation.Root, "stable-installation");
        File.CreateSymbolicLink(link, installation.MacCli);
        Assert.IsNull(TrayStartupEntry.GetUnavailableReason(options with { StartupCliPath = link }, true, false, linux: false));

        File.Delete(link);
        var versioned = Path.Combine(installation.BundleRoot, "aspire");
        File.Copy(installation.MacCli, versioned);
        File.CreateSymbolicLink(link, versioned);
        Assert.AreEqual("Launch at sign-in cannot use a CLI inside an extracted version bundle.",
            TrayStartupEntry.GetUnavailableReason(options with { CliPath = versioned, StartupCliPath = link }, true, false, linux: false));
    }

    [TestMethod]
    public void WindowsRunCommandQuotesArgumentsRatherThanInterpolatingShellCode()
    {
        Assert.AreEqual("\"C:\\Profile & A\\aspire-tray-login.exe\" \"login-start\" \"--cli\" \"C:\\CLI & tools\\aspire.exe\"",
            WindowsTrayStartupSettings.BuildRunCommand(@"C:\Profile & A\aspire-tray-login.exe", @"C:\CLI & tools\aspire.exe"));
        Assert.AreEqual("\"C:\\tray.exe\" \"login-start\" \"--cli\" \"C:\\quoted\\\"name\\aspire.exe\"",
            WindowsTrayStartupSettings.BuildRunCommand(@"C:\tray.exe", "C:\\quoted\"name\\aspire.exe"));
    }

    [TestMethod]
    public void LoginBootstrapRejectsMissingAndManagedCliWithoutLaunchingAnything()
    {
        using var installation = new TestTrayStartupInstallation();
        File.WriteAllText(Path.ChangeExtension(installation.WindowsCli, ".runtimeconfig.json"), "{}");
        Assert.ThrowsExactly<InvalidOperationException>(() => WindowsLoginBootstrap.CreateStartInfo(installation.WindowsCli));
        File.Delete(installation.WindowsCli);
        Assert.ThrowsExactly<InvalidOperationException>(() => WindowsLoginBootstrap.CreateStartInfo(installation.WindowsCli));
    }
}
