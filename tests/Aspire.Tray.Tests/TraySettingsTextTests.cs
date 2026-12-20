// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests;

[TestClass]
public class TraySettingsTextTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AvailableStartupDoesNotShowAnOptionalMessage(bool enabled)
    {
        Assert.AreEqual("", TraySettingsText.GetStartupStatus(new(enabled, true, "Installation details."), null));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnavailableStartupShowsOnlyTheStableNativeInstallationRequirement(bool enabled)
    {
        Assert.AreEqual("Launch at sign-in requires a stable native CLI installation.",
            TraySettingsText.GetStartupStatus(new(enabled, false, "Long installation and operating system details."), null));
    }

    [TestMethod]
    [DataRow(false, "off")]
    [DataRow(true, "on")]
    public void WriteErrorsRetainTheActualRegistrationState(bool enabled, string state)
    {
        var error = TraySettingsText.GetWriteError(new IOException("Access denied."));

        Assert.AreEqual($"Could not change launch at sign-in: Access denied.{Environment.NewLine}Launch at sign-in is {state}.",
            TraySettingsText.GetStartupStatus(new(enabled, true, null), error));
    }

    [TestMethod]
    public void ReadErrorsPreserveWriteFailureAndRetryInstructions()
    {
        var error = TraySettingsText.GetReadError(new IOException("Read failed."), "Write failed.");

        Assert.AreEqual(string.Join(Environment.NewLine,
            "Write failed.", "Could not read launch at sign-in: Read failed.", "Close and reopen Settings to retry."), error);
    }
}
