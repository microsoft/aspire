// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.Versioning;
using System.Xml.Linq;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class MacTrayStartupSettingsTests
{
    public static bool SupportsMac => OperatingSystem.IsMacOS();

    [TestMethod]
    public void RegistrationContainsOnlyTheOneShotCliCommandAndEscapesXml()
    {
        const string cli = "/opt/Aspire \"A & B\"/aspire";
        var xml = XDocument.Parse(MacTrayStartupSettings.Serialize(cli));
        Assert.AreEqual("plist", xml.Root!.Name.LocalName);
        Assert.AreEqual("1.0", xml.Root.Attribute("version")!.Value);
        var entries = xml.Root.Element("dict")!.Elements().ToArray();
        Assert.AreSequenceEqual(["key", "string", "key", "array", "key", "true"], entries.Select(entry => entry.Name.LocalName));
        Assert.AreSequenceEqual(["Label", MacTrayStartupSettings.Label, "ProgramArguments", "RunAtLoad"],
            new[] { entries[0].Value, entries[1].Value, entries[2].Value, entries[4].Value });
        Assert.AreSequenceEqual([cli, "tray", "start", "--non-interactive", "--nologo"], entries[3].Elements("string").Select(value => value.Value));
    }

    [TestMethod]
    public void ReadAndDisableAreSideEffectFreeUntilExplicitEnable()
    {
        using var installation = new TestTrayStartupInstallation();
        var settings = Create(installation);
        Assert.IsFalse(settings.Read().Enabled);
        Assert.IsTrue(settings.Read().CanEnable);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
        Assert.IsFalse(Directory.Exists(installation.LaunchAgents));

        Assert.IsTrue(settings.SetEnabled(true).Enabled);
        var path = Path.Combine(installation.LaunchAgents, MacTrayStartupSettings.FileName);
        var original = File.ReadAllText(path);
        Assert.IsTrue(settings.SetEnabled(true).Enabled);
        Assert.AreEqual(original, File.ReadAllText(path));

        var reopened = Create(installation);
        Assert.IsTrue(reopened.Read().Enabled);
        Assert.IsFalse(reopened.SetEnabled(false).Enabled);
        Assert.IsEmpty(Directory.GetFiles(installation.LaunchAgents));
    }

    [TestMethod]
    public void DisablingRemainsAvailableWithoutAStableCli()
    {
        using var installation = new TestTrayStartupInstallation();
        Create(installation).SetEnabled(true);
        var options = installation.Options(windows: false) with { StartupCliPath = null };
        var settings = new MacTrayStartupSettings(options, nativeFrontend: false, installation.LaunchAgents);
        var state = settings.Read();
        Assert.IsTrue(state.Enabled);
        Assert.IsFalse(state.CanEnable);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
    }

    [TestMethod]
    public void ForeignRegistrationIsPreserved()
    {
        using var installation = new TestTrayStartupInstallation();
        Directory.CreateDirectory(installation.LaunchAgents);
        var path = Path.Combine(installation.LaunchAgents, MacTrayStartupSettings.FileName);
        File.WriteAllText(path, "<plist><dict><key>KeepAlive</key><true/></dict></plist>");
        var original = File.ReadAllText(path);
        var settings = Create(installation);

        Assert.ThrowsExactly<InvalidOperationException>(settings.Read);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(false));
        Assert.AreEqual(original, File.ReadAllText(path));
    }

    [TestMethod]
    public void ExternalReplacementAfterReadIsPreserved()
    {
        using var installation = new TestTrayStartupInstallation();
        var settings = Create(installation);
        settings.SetEnabled(true);
        var path = Path.Combine(installation.LaunchAgents, MacTrayStartupSettings.FileName);
        var changed = MacTrayStartupSettings.Serialize(Path.Combine(installation.Root, "another-cli"));
        File.WriteAllText(path, changed);

        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(false));
        Assert.AreEqual(changed, File.ReadAllText(path));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(MacTrayStartupSettingsTests), nameof(SupportsMac), IgnoreMessage = "Unix permissions and links are checked on macOS.")]
    [SupportedOSPlatform("macos")]
    public void WritesArePrivateWithoutChangingLaunchAgentsPermissions()
    {
        using var installation = new TestTrayStartupInstallation();
        Directory.CreateDirectory(installation.LaunchAgents);
        var permissions = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(installation.LaunchAgents, permissions);
        Create(installation).SetEnabled(true);

        Assert.AreEqual(permissions, File.GetUnixFileMode(installation.LaunchAgents));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(Path.Combine(installation.LaunchAgents, MacTrayStartupSettings.FileName)));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(MacTrayStartupSettingsTests), nameof(SupportsMac), IgnoreMessage = "Symlink creation is checked on macOS.")]
    public void SymlinkedRegistrationCannotBeReadOrOverwritten()
    {
        using var installation = new TestTrayStartupInstallation();
        Directory.CreateDirectory(installation.LaunchAgents);
        var outside = Path.Combine(installation.Root, "unrelated.plist");
        File.WriteAllText(outside, "unrelated");
        File.CreateSymbolicLink(Path.Combine(installation.LaunchAgents, MacTrayStartupSettings.FileName), outside);

        Assert.ThrowsExactly<InvalidOperationException>(() => Create(installation).SetEnabled(true));
        Assert.AreEqual("unrelated", File.ReadAllText(outside));
    }

    private static MacTrayStartupSettings Create(TestTrayStartupInstallation installation)
        => new(installation.Options(windows: false), nativeFrontend: true, installation.LaunchAgents);
}
