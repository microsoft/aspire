// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;
using Aspire.Tray.Tests.Helpers;
using Microsoft.Win32;

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsTrayStartupSettingsTests
{
    public static bool SupportsWindows => OperatingSystem.IsWindows();

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayStartupSettingsTests), nameof(SupportsWindows), IgnoreMessage = "Registry behavior requires Windows; this test never uses the real Run key.")]
    [SupportedOSPlatform("windows")]
    public void RegistryStoreTouchesOnlyItsValueInAnIsolatedKey()
    {
        var path = $@"Software\Aspire.Tray.Tests\Startup-{Guid.NewGuid():N}";
        var store = new WindowsRunStartupRegistrationStore(Registry.CurrentUser, path, "AspireTray");
        try
        {
            Assert.IsNull(store.Read());
            using var absent = Registry.CurrentUser.OpenSubKey(path);
            Assert.IsNull(absent);
            store.Write(null, "owned");
            using (var key = Registry.CurrentUser.OpenSubKey(path, writable: true))
            {
                Assert.IsNotNull(key);
                key.SetValue("OtherApplication", "unchanged");
                key.SetValue("AspireTray", "external");
            }
            Assert.ThrowsExactly<InvalidOperationException>(() => store.Write("owned", null));
            Assert.AreEqual("external", store.Read());
            store.Write("external", null);
            using var remaining = Registry.CurrentUser.OpenSubKey(path);
            Assert.IsNotNull(remaining);
            Assert.AreEqual("unchanged", remaining.GetValue("OtherApplication"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    [TestMethod]
    public void ReadingOrDisablingDoesNotInstallAnything()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);

        Assert.IsFalse(settings.Read().Enabled);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
        Assert.AreEqual(0, store.WriteCount);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(installation.Bootstrap)));
    }

    [TestMethod]
    public void EnableCopiesTheGuiAndRegistersOnlyTheBootstrap()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);

        Assert.IsTrue(settings.SetEnabled(true).Enabled);
        Assert.AreEqual(WindowsTrayStartupSettings.BuildRunCommand(installation.Bootstrap, installation.WindowsCli), store.Value);
        Assert.AreSequenceEqual(File.ReadAllBytes(installation.SourceGui), File.ReadAllBytes(installation.Bootstrap));
        var timestamp = File.GetLastWriteTimeUtc(installation.Bootstrap);
        Assert.IsTrue(settings.SetEnabled(true).Enabled);
        Assert.AreEqual(1, store.WriteCount);
        Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(installation.Bootstrap));

        var reopened = installation.WindowsSettings(store, nativeFrontend: true);
        Assert.IsTrue(reopened.Read().Enabled);
        Assert.IsFalse(reopened.SetEnabled(false).Enabled);
        Assert.IsNull(store.Value);
        Assert.IsTrue(File.Exists(installation.Bootstrap));
    }

    [TestMethod]
    public void DisableDoesNotRequireTheOriginalCliOrNativeDevelopmentHost()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        installation.WindowsSettings(store, nativeFrontend: true).SetEnabled(true);
        File.Delete(installation.WindowsCli);
        var settings = installation.WindowsSettings(store, nativeFrontend: false);

        Assert.IsTrue(settings.Read().Enabled);
        Assert.IsFalse(settings.Read().CanEnable);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
        Assert.IsNull(store.Value);
    }

    [TestMethod]
    [DataRow("foreign.exe --run")]
    [DataRow("")]
    public void UnrelatedRunValueIsNeverChanged(string registration)
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore { Value = registration };
        var settings = installation.WindowsSettings(store, nativeFrontend: true);

        Assert.ThrowsExactly<InvalidOperationException>(settings.Read);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(false));
        Assert.AreEqual(registration, store.Value);
        Assert.AreEqual(0, store.WriteCount);
    }

    [TestMethod]
    public void ExternalEditBetweenReadAndToggleIsNotOverwritten()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);
        settings.Read();
        store.Value = WindowsTrayStartupSettings.BuildRunCommand(installation.Bootstrap, Path.Combine(installation.Root, "different.exe"));

        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.AreEqual(0, store.WriteCount);
    }

    [TestMethod]
    public void StoreRechecksAnExternalEditImmediatelyBeforeWrite()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);
        settings.Read();
        store.BeforeWrite = () => store.Value = "external";

        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.AreEqual("external", store.Value);
        Assert.AreEqual(0, store.WriteCount);
    }

    [TestMethod]
    public void UnownedOrModifiedBootstrapIsPreserved()
    {
        using var installation = new TestTrayStartupInstallation();
        Directory.CreateDirectory(Path.GetDirectoryName(installation.Bootstrap)!);
        File.Copy(installation.SourceGui, installation.Bootstrap);
        var original = File.ReadAllBytes(installation.Bootstrap);
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);

        Assert.IsFalse(settings.Read().CanEnable);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.AreSequenceEqual(original, File.ReadAllBytes(installation.Bootstrap));
        Assert.IsNull(store.Value);
    }

    [TestMethod]
    public void ManagedGuiCannotBeCopiedAsTheBootstrap()
    {
        using var installation = new TestTrayStartupInstallation();
        File.WriteAllText(Path.ChangeExtension(installation.SourceGui, ".runtimeconfig.json"), "{}");
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);

        Assert.IsFalse(settings.Read().CanEnable);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.IsFalse(File.Exists(installation.Bootstrap));
        Assert.IsNull(store.Value);
    }

    [TestMethod]
    public void EnvironmentVariableDelimitersCannotChangeTheRegisteredPath()
    {
        using var installation = new TestTrayStartupInstallation();
        var cli = Path.Combine(installation.Root, "%INSTALL%.exe");
        File.Copy(installation.WindowsCli, cli);
        var options = installation.Options(windows: true) with { CliPath = cli, StartupCliPath = cli };
        var store = new TestTrayStartupRegistrationStore();
        var settings = new WindowsTrayStartupSettings(options, true, installation.SourceGui, installation.Bootstrap, store);

        Assert.IsFalse(settings.Read().CanEnable);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.AreEqual(0, store.WriteCount);
    }

    [TestMethod]
    public void BootstrapRemainsStableAcrossBackendUpgradesAndCanBeDisabledAfterExternalChanges()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        var settings = installation.WindowsSettings(store, nativeFrontend: true);
        settings.SetEnabled(true);
        var original = File.ReadAllBytes(installation.Bootstrap);
        using (var source = new FileStream(installation.SourceGui, FileMode.Append, FileAccess.Write))
        {
            source.WriteByte(1);
        }
        settings.SetEnabled(false);
        settings.SetEnabled(true);
        Assert.AreSequenceEqual(original, File.ReadAllBytes(installation.Bootstrap));

        File.AppendAllText(installation.Bootstrap, "external edit");
        Assert.IsFalse(settings.Read().CanEnable);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
        Assert.IsNull(store.Value);
    }

    [TestMethod]
    public void OverlongRunCommandCannotBeEnabled()
    {
        using var installation = new TestTrayStartupInstallation();
        var store = new TestTrayStartupRegistrationStore();
        // The root is much shorter on Linux runners than on macOS. Make the command
        // exceed the Run key limit independently of the machine's temporary path.
        var bootstrap = Path.Combine(installation.Root, new string('a', 150), new string('b', 150), "aspire-tray-login.exe");
        var settings = new WindowsTrayStartupSettings(installation.Options(windows: true), true, installation.SourceGui, bootstrap, store);

        Assert.IsFalse(settings.Read().CanEnable);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
        Assert.AreEqual(0, store.WriteCount);
    }

    [TestMethod]
    [DataRow(260, true)]
    [DataRow(261, false)]
    public void RunCommandLengthLimitIsExact(int length, bool canEnable)
    {
        using var installation = new TestTrayStartupInstallation();
        var originalLength = WindowsTrayStartupSettings.BuildRunCommand(installation.Bootstrap, installation.WindowsCli).Length;
        Assert.IsTrue(originalLength < 260);
        var cli = Path.Combine(installation.Root, new string('a', length - originalLength) + Path.GetFileName(installation.WindowsCli));
        File.Copy(installation.WindowsCli, cli);
        var options = installation.Options(windows: true) with { CliPath = cli, StartupCliPath = cli };
        var store = new TestTrayStartupRegistrationStore();
        var settings = new WindowsTrayStartupSettings(options, true, installation.SourceGui, installation.Bootstrap, store);

        Assert.AreEqual(length, WindowsTrayStartupSettings.BuildRunCommand(installation.Bootstrap, cli).Length);
        Assert.AreEqual(canEnable, settings.Read().CanEnable);
        if (canEnable)
        {
            Assert.IsTrue(settings.SetEnabled(true).Enabled);
            Assert.AreEqual(length, store.Value!.Length);
        }
        else
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(true));
            Assert.AreEqual(0, store.WriteCount);
        }
    }

    [TestMethod]
    public void BootstrapUsesOnlyExplicitTrayStartArgumentsWithoutAConsole()
    {
        using var installation = new TestTrayStartupInstallation();
        var start = WindowsLoginBootstrap.CreateStartInfo(installation.WindowsCli);

        Assert.AreEqual(installation.WindowsCli, start.FileName);
        Assert.IsFalse(start.UseShellExecute);
        Assert.IsTrue(start.CreateNoWindow);
        Assert.IsTrue(start.RedirectStandardInput);
        Assert.IsTrue(start.RedirectStandardOutput);
        Assert.IsTrue(start.RedirectStandardError);
        Assert.AreSequenceEqual(["tray", "start", "--non-interactive", "--nologo"], start.ArgumentList);
    }
}
