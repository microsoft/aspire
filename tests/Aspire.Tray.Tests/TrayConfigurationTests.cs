// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayConfigurationTests
{
    [TestMethod]
    [DataRow("0", 0)]
    [DataRow("1", 1)]
    [DataRow("10", 10)]
    [DataRow("50", 50)]
    [DataRow("\"0\"", 0)]
    [DataRow("\"1\"", 1)]
    [DataRow("\"10\"", 10)]
    [DataRow("\"50\"", 50)]
    public void LoadsNumericAndCliStringLimitsWithoutChangingOtherSettings(string value, int expected)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");
        var contents = $$"""
            {
              // Existing CLI configuration is not owned by the tray.
              "features": { "example": "preserve" },
              "tray": { "recentAppHostLimit": {{value}}, },
            }
            """;
        File.WriteAllText(path, contents);

        Assert.AreEqual(expected, TrayConfiguration.LoadRecentAppHostLimit(path));
        Assert.AreEqual(contents, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"tray\":{}}")]
    [DataRow("{\"features\":{\"example\":\"preserve\"}}")]
    public void MissingSettingUsesTen(string contents)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");
        File.WriteAllText(path, contents);

        Assert.AreEqual(10, TrayConfiguration.LoadRecentAppHostLimit(path));
        Assert.AreEqual(contents, File.ReadAllText(path));
    }

    [TestMethod]
    public void MissingFileUsesTenWithoutCreatingIt()
    {
        using var directory = new TestTrayStateDirectory();
        Assert.AreEqual(10, TrayConfiguration.LoadRecentAppHostLimit(directory.StatePath));
        Assert.IsFalse(File.Exists(directory.StatePath));
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("51")]
    [DataRow("1.5")]
    [DataRow("1.0")]
    [DataRow("2147483648")]
    [DataRow("\"-1\"")]
    [DataRow("\"51\"")]
    [DataRow("\"1.5\"")]
    [DataRow("\"2147483648\"")]
    [DataRow("\"invalid\"")]
    [DataRow("\"\"")]
    [DataRow("null")]
    [DataRow("true")]
    [DataRow("[]")]
    [DataRow("{}")]
    public void InvalidPresentSettingIsActionableAndNeverFallsBack(string value)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");
        var contents = $$"""{ "tray": { "recentAppHostLimit": {{value}} } }""";
        File.WriteAllText(path, contents);

        AssertConfigurationError(path);
        Assert.AreEqual(contents, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{broken")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{\"tray\":null}")]
    [DataRow("{\"tray\":10}")]
    [DataRow("{\"tray\":{\"recentAppHostLimit\":1,\"recentAppHostLimit\":2}}")]
    [DataRow("{\"tray\":{\"recentAppHostLimit\":1},\"tray:recentAppHostLimit\":2}")]
    public void MalformedConfigurationIsActionableAndPreserved(string contents)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");
        File.WriteAllText(path, contents);

        AssertConfigurationError(path);
        Assert.AreEqual(contents, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("{\"TRAY\":{\"RECENTAPPHOSTLIMIT\":\"1\"}}")]
    [DataRow("{\"tray:recentAppHostLimit\":1}")]
    public void SupportsCliCaseInsensitiveAndFlattenedConfigurationKeys(string contents)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");
        File.WriteAllText(path, contents);

        Assert.AreEqual(1, TrayConfiguration.LoadRecentAppHostLimit(path));
    }

    [TestMethod]
    public void UnreadableConfigurationIsNotTreatedAsMissing()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("config/aspire.config.json");

        AssertConfigurationError(Path.GetDirectoryName(path)!);
    }

    [TestMethod]
    [DataRow("script", "installed/bin/aspire", "installed")]
    [DataRow("localhive", "installed/bin/aspire", "installed")]
    [DataRow("pr", "installed/dogfood/pr-123/bin/aspire", "installed")]
    [DataRow("brew", "installed/bin/aspire", "configured")]
    [DataRow("unknown", "installed/bin/aspire", "configured")]
    [DataRow("pr", "installed/not-dogfood/pr-123/bin/aspire", "configured")]
    public void SelectsTheCliCanonicalGlobalSettingsPath(string source, string relativeBinary, string expectedHome)
    {
        using var directory = new TestTrayStateDirectory();
        var marker = directory.CreateAppHost("marker");
        var root = Path.GetDirectoryName(marker)!;
        var binary = directory.CreateAppHost(relativeBinary);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(binary)!, ".aspire-install.json"),
            $$"""{"source":"{{source}}"}""");

        Assert.AreEqual(Path.Combine(root, expectedHome, "aspire.config.json"),
            TrayConfiguration.GetSettingsPath(binary, Path.Combine(root, "configured"), Path.Combine(root, "user")));
        Assert.AreEqual(Path.Combine(root, expectedHome, "tray", "apphosts.json"),
            TrayConfiguration.GetSavedStatePath(binary, Path.Combine(root, "configured"), Path.Combine(root, "user")));
    }

    [TestMethod]
    public void DefaultGlobalSettingsPathIsInExplicitUserProfile()
    {
        using var directory = new TestTrayStateDirectory();
        var binary = directory.CreateAppHost("bin/aspire");
        var user = Path.GetDirectoryName(binary)!;

        Assert.AreEqual(Path.Combine(user, ".aspire", "aspire.config.json"),
            TrayConfiguration.GetSettingsPath(binary, null, user));
        Assert.AreEqual(Path.Combine(user, ".aspire", "tray", "apphosts.json"),
            TrayConfiguration.GetSavedStatePath(binary, null, user));
        Assert.AreEqual(Path.Combine(user, "custom-home", "tray", "apphosts.json"),
            TrayConfiguration.GetSavedStatePath(binary, Path.Combine(user, "custom-home"), user));
    }

    private static void AssertConfigurationError(string path)
    {
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => TrayConfiguration.LoadRecentAppHostLimit(path));
        Assert.AreEqual($"Unable to read tray.recentAppHostLimit from '{path}'. The file must contain a valid JSON object "
            + "and tray.recentAppHostLimit must be an integer from 0 to 50. "
            + "Fix the file or run 'aspire config set tray.recentAppHostLimit 10 --global', then restart the tray.", exception.Message);
    }
}
