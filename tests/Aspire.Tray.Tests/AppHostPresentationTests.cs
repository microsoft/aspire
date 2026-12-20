// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;

namespace Aspire.Tray.Tests;

[TestClass]
public class AppHostPresentationTests
{
    [TestMethod]
    public void SubtitleSeparatesProjectNameFromDirectoryContextAndInstancePid()
    {
        var host = new AppHostInfo(Path.GetFullPath("worktree-a/apphost/apphost.cs"), 42, null);

        Assert.AreEqual("worktree-a", AppHostPresentation.GetTitle(host));
        Assert.AreEqual($"{Path.Combine("worktree-a", "apphost")} \u00b7 PID 42", AppHostPresentation.GetSubtitle(host));
        Assert.AreEqual($"apphost - {Path.Combine("worktree-a", "apphost")} (PID 42)", AppHostPresentation.GetLabel(host));
        Assert.AreEqual(Path.GetFullPath("worktree-a/apphost"), AppHostPresentation.GetDirectory(host));
    }

    [TestMethod]
    [DataRow("worktree-a/apphost.mts", "worktree-a")]
    [DataRow("worktree-a/AppHost/AppHost.csproj", "worktree-a")]
    [DataRow("worktree-a/Shop.AppHost/Shop.AppHost.csproj", "Shop")]
    [DataRow("worktree-a/Shop.AppHost/apphost.cs", "Shop")]
    [DataRow("worktree-a/custom-app.cs", "custom-app")]
    [DataRow("worktree\nbranch/AppHost/apphost.cs", "worktree branch")]
    [DataRow("worktree-a/my\nproject.AppHost/my\nproject.AppHost.csproj", "my project")]
    public void NamesPreferTheProjectOrWorktreeOverGenericAppHostNames(string path, string expected)
    {
        var host = new AppHostInfo(Path.GetFullPath(path), 42, null);

        Assert.AreEqual(expected, AppHostPresentation.GetDisplayName(host));
        Assert.AreEqual(expected, AppHostPresentation.GetTitle(host));
    }

    [TestMethod]
    public void SameProjectInDifferentWorktreesKeepsItsLocationVisible()
    {
        var first = new AppHostInfo(Path.GetFullPath("worktree-a/Shop.AppHost/Shop.AppHost.csproj"), 42, null);
        var second = new AppHostInfo(Path.GetFullPath("worktree-b/Shop.AppHost/Shop.AppHost.csproj"), 43, null);

        Assert.AreEqual("Shop", AppHostPresentation.GetTitle(first));
        Assert.AreEqual("Shop", AppHostPresentation.GetTitle(second));
        Assert.AreEqual($"{Path.Combine("worktree-a", "Shop.AppHost")} \u00b7 PID 42", AppHostPresentation.GetSubtitle(first));
        Assert.AreEqual($"{Path.Combine("worktree-b", "Shop.AppHost")} \u00b7 PID 43", AppHostPresentation.GetSubtitle(second));
    }

    [TestMethod]
    [DataRow("\U0001F469\u200D\U0001F4BB", 44)]
    [DataRow("\U0001F469\u200D\U0001F4BB", 45)]
    [DataRow("\U0001F469\u200D\U0001F4BB", 60)]
    [DataRow("e\u0301", 60)]
    [DataRow("\U0001F600", 60)]
    public void LongNamesKeepBothEndsAndPreserveGraphemes(string grapheme, int count)
    {
        var name = string.Concat(Enumerable.Repeat(grapheme, count));
        var host = new AppHostInfo(Path.GetFullPath($"{name}/apphost.cs"), 42, null);
        var expected = count <= 44
            ? name
            : string.Concat(Enumerable.Repeat(grapheme, 21)) + "\u2026" + string.Concat(Enumerable.Repeat(grapheme, 22));

        Assert.AreEqual(name, AppHostPresentation.GetDisplayName(host));
        Assert.AreEqual(expected, AppHostPresentation.GetTitle(host));
        Assert.AreEqual(Math.Min(count, 44), StringInfo.ParseCombiningCharacters(AppHostPresentation.GetTitle(host)).Length);
    }

    [TestMethod]
    [DataRow("\U0001F469\u200D\U0001F4BB")]
    [DataRow("e\u0301")]
    [DataRow("\U0001F600")]
    public void CompactLocationsKeepBothEndsWithoutSplittingGraphemes(string grapheme)
    {
        var parent = string.Concat(Enumerable.Repeat(grapheme, 22));
        var directory = string.Concat(Enumerable.Repeat(grapheme, 24));
        var path = Path.GetFullPath(Path.Combine(parent, directory, "apphost.cs"));
        var expected = string.Concat(Enumerable.Repeat(grapheme, 21)) + "\u2026" + string.Concat(Enumerable.Repeat(grapheme, 22));

        var location = AppHostPresentation.GetCompactLocation(path);

        Assert.AreEqual(expected, location);
        Assert.AreEqual(44, StringInfo.ParseCombiningCharacters(location).Length);
    }

    [TestMethod]
    [DataRow("my\nproject\tname", "my project name")]
    [DataRow("my\r\nproject\tname", "my project name")]
    [DataRow("my\u0085project\u2028name\u2029end", "my project name end")]
    public void MenuLabelsDoNotIntroduceExtraLines(string name, string expected)
    {
        var path = Path.GetFullPath($"worktree\nbranch/apphost/{name}.cs");
        var host = new AppHostInfo(path, 42, null);
        var location = Path.Combine("worktree branch", "apphost");

        Assert.AreEqual(expected, AppHostPresentation.GetDisplayName(host));
        Assert.AreEqual(expected, AppHostPresentation.GetTitle(host));
        Assert.AreEqual($"{location} \u00b7 PID 42", AppHostPresentation.GetSubtitle(host));
        Assert.AreEqual($"{expected} - {location} (PID 42)", AppHostPresentation.GetLabel(host));
        Assert.AreEqual(path, host.AppHostPath);
        Assert.AreEqual(Path.GetDirectoryName(path), AppHostPresentation.GetDirectory(host));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("file:///tmp/example")]
    [DataRow("javascript:alert(1)")]
    [DataRow("https://user:password@localhost/")]
    [DataRow("/relative")]
    public void NonBrowserAndCredentialBearingUrlsAreDisabled(string? url)
    {
        Assert.IsNull(new AppHostInfo(Path.GetFullPath("apphost.cs"), 42, url).DashboardUri);
    }

    [TestMethod]
    public void DashboardLoginQueryIsPreservedForBrowserNavigation()
    {
        const string Url = "https://localhost:1234/login?t=example-test-token";
        Assert.AreEqual(Url, new AppHostInfo(Path.GetFullPath("apphost.cs"), 42, Url).DashboardUri?.AbsoluteUri);
    }
}
