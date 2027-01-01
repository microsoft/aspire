// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Maui.Utilities;

namespace Aspire.Hosting.Maui.Tests;

public class MauiAndroidDeviceSelectionTests
{
    [Theory]
    [InlineData("-s emulator-5554", "emulator-5554")]
    [InlineData("-s 192.168.1.100:5555", "192.168.1.100:5555")]
    [InlineData("-e", null)]
    [InlineData("-d", null)]
    [InlineData("-s", null)]
    public void GetSerial_ReturnsSerialOnlyForSpecificTarget(string adbTarget, string? expectedSerial)
    {
        Assert.Equal(expectedSerial, MauiAndroidDeviceSelection.GetSerial(adbTarget));
    }

    [Theory]
    [InlineData("-d", true)]
    [InlineData(" -d ", true)]
    [InlineData("-e", false)]
    [InlineData("-s emulator-5554", false)]
    public void IsOnlyUsbDevice_MatchesOnlyTheUsbSwitch(string adbTarget, bool expected)
    {
        Assert.Equal(expected, MauiAndroidDeviceSelection.IsOnlyUsbDevice(adbTarget));
    }

    [Theory]
    [InlineData("0A041FDD400327\n", "0A041FDD400327")]
    [InlineData("  emulator-5554\r\n", "emulator-5554")]
    [InlineData("unknown\n", null)]
    [InlineData("", null)]
    public void ParseSerialNumber_ReturnsNullWhenAdbNamesNoDevice(string output, string? expectedSerial)
    {
        Assert.Equal(expectedSerial, AndroidEmulatorEnumerator.ParseSerialNumber(output));
    }
}
