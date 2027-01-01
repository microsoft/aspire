// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;

namespace Aspire.Cli.Tests.Utils;

public class PackageSourceRedactorTests
{
    [Theory]
    [InlineData("https://api.nuget.org/v3/index.json", "https://api.nuget.org/v3/index.json")]
    [InlineData("  https://api.nuget.org/v3/index.json  ", "https://api.nuget.org/v3/index.json")]
    [InlineData("https://user:pat@feed.example.com/v3/index.json", "https://***@feed.example.com/v3/index.json")]
    [InlineData("https://feed.example.com/v3/index.json?sig=secret", "https://feed.example.com/v3/index.json")]
    [InlineData("https://feed.example.com/v3/index.json#fragment", "https://feed.example.com/v3/index.json")]
    [InlineData("https://user:pat@feed.example.com/v3/index.json?sig=secret#fragment", "https://***@feed.example.com/v3/index.json")]
    public void RedactForDisplay_RedactsHttpSources(string source, string expected)
    {
        Assert.Equal(expected, PackageSourceRedactor.RedactForDisplay(source));
    }

    [Theory]
    [InlineData("https://user:p@ss@host/path")]
    [InlineData("https://user:p#word@host/")]
    [InlineData("http://foo bar/path")]
    [InlineData("  HTTPS://user:p@ss@host/path  ")]
    public void RedactForDisplay_FailsClosedForMalformedHttpSources(string source)
    {
        Assert.Equal("<unparseable http source>", PackageSourceRedactor.RedactForDisplay(source));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    [InlineData("/tmp/aspire-packages", "/tmp/aspire-packages")]
    [InlineData(@"C:\packages", @"C:\packages")]
    [InlineData("file:///tmp/aspire-packages", "file:///tmp/aspire-packages")]
    [InlineData("/tmp/aspire/some path with [brackets]", "/tmp/aspire/some path with [brackets]")]
    public void RedactForDisplay_PreservesNonHttpSources(string source, string expected)
    {
        Assert.Equal(expected, PackageSourceRedactor.RedactForDisplay(source));
    }

    [Theory]
    [InlineData(
        "  HTTPS://user:secret@HOST.example/Feed?sig=secret  ",
        "HTTPS://user:secret@HOST.example/Feed?sig=secret",
        "Restore failed for https://***@host.example/Feed.")]
    [InlineData(
        "  HTTPS://user:secret@HOST.example/Feed?sig=secret  ",
        "https://user:secret@host.example/Feed?sig=secret",
        "Restore failed for https://***@host.example/Feed.")]
    [InlineData(
        "  https://user:p#word@host/  ",
        "https://user:p#word@host/",
        "Restore failed for <unparseable http source>.")]
    [InlineData(
        "https://[::1]/feed?sig=secret",
        "https://[::1]/feed?sig=secret",
        "Restore failed for https://[::1]/feed.")]
    public void RedactOccurrences_RedactsNormalizedDiagnosticSpellings(
        string source,
        string diagnosticSpelling,
        string expected)
    {
        var result = PackageSourceRedactor.RedactOccurrences(
            $"Restore failed for {diagnosticSpelling}.",
            [source]);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void RedactOccurrences_RedactsKnownCredentialsInDerivedResourceUrls()
    {
        const string source =
            "https://user:p%40ss@feed.example.com/v3/index.json?sig=secret&se=expiry#fragment";
        const string diagnostic =
            "GET https://user:p%40ss@cdn.example.com/v3-flatcontainer/package/index.json" +
            "?se=expiry&cache=hit&sig=secret#fragment; secret remains ordinary text.";

        var result = PackageSourceRedactor.RedactOccurrences(diagnostic, [source]);

        Assert.Equal(
            "GET https://***@cdn.example.com/v3-flatcontainer/package/index.json" +
            "?***&cache=hit&***#***; secret remains ordinary text.",
            result);
    }

    [Theory]
    [InlineData(
        "Restore failed for 'https://user:dummy@feed.example.com/v3/index.json'.",
        "Restore failed for 'https://***@feed.example.com/v3/index.json'.")]
    [InlineData(
        "Source: \"https://feed.example.com/v3/index.json?token=dummy#section\"",
        "Source: \"https://feed.example.com/v3/index.json\"")]
    [InlineData(
        "Source (\"https://feed.example.com/feed?token=dummy;/example/value\").",
        "Source (\"https://feed.example.com/feed\").")]
    [InlineData(
        "Source: \"https://feed.example.com/feed#dummy,./example/value\".",
        "Source: \"https://feed.example.com/feed\".")]
    [InlineData(
        "Source: \"https://user:dummy'password@feed.example.com/v3/index.json\"",
        "Source: \"https://***@feed.example.com/v3/index.json\"")]
    [InlineData(
        "Source: 'https://user:dummy'password@feed.example.com/v3/index.json'",
        "Source: 'https://***@feed.example.com/v3/index.json'")]
    [InlineData(
        "Source: 'https://feed.example.com/feed?token=dummy',value'.",
        "Source: 'https://feed.example.com/feed'.")]
    [InlineData(
        "Source: 'https://feed.example.com/feed#dummy'.section'.",
        "Source: 'https://feed.example.com/feed'.")]
    [InlineData(
        "Feeds: 'https://first.example.com/feed?token=dummy','https://user:dummy'password@second.example.com/feed'",
        "Feeds: 'https://first.example.com/feed','https://***@second.example.com/feed'")]
    [InlineData(
        "Feeds: 'https://user:dummy'.password@first.example.com/feed?token=dummy,https://example.com/value';'https://second.example.com/feed#section'",
        "Feeds: 'https://***@first.example.com/feed';'https://second.example.com/feed'")]
    [InlineData(
        @"Feeds: 'https://feed.example.com/feed#dummy;C:\example\value';/local/packages",
        "Feeds: 'https://feed.example.com/feed';/local/packages")]
    [InlineData(
        "Source: 'https://user:dummy@alias'.suffix@feed.example.com/feed'",
        "Source: '<unparseable http source>'")]
    [InlineData(
        "Feeds:\n  http://first.example.com/feed?token=dummy\n  https://second.example.com/feed#section",
        "Feeds:\n  http://first.example.com/feed\n  https://second.example.com/feed")]
    [InlineData(
        "Feeds (https://first.example.com/feed?token=dummy;https://second.example.com/feed#section).",
        "Feeds (https://first.example.com/feed;https://second.example.com/feed).")]
    [InlineData(
        "Feeds: https://feed.example.com/feed?token=dummy;/local/packages",
        "Feeds: https://feed.example.com/feed;/local/packages")]
    [InlineData(
        @"Feeds: https://feed.example.com/feed#section;C:\packages",
        @"Feeds: https://feed.example.com/feed;C:\packages")]
    [InlineData(
        "Feeds: https://feed.example.com/feed?token=dummy;file:///local/packages",
        "Feeds: https://feed.example.com/feed;file:///local/packages")]
    [InlineData(
        "Source: HTTPS://feed.example.com/feed?token=dummy",
        "Source: https://feed.example.com/feed")]
    [InlineData(
        "See https://first.example.com/feed and https://second.example.com/feed for details.",
        "See https://first.example.com/feed and https://second.example.com/feed for details.")]
    [InlineData("Restore failed for package Example.Package.", "Restore failed for package Example.Package.")]
    public void RedactDiagnosticOutput_RedactsHttpSourcesWithoutConfiguredSources(string diagnostic, string expected)
    {
        Assert.Equal(expected, PackageSourceRedactor.RedactDiagnosticOutput(diagnostic, []));
    }

    [Fact]
    public void RedactDiagnosticOutput_RedactsConfiguredAndUnconfiguredSources()
    {
        const string source = "https://configured.example.com/feed?token=dummy";
        var diagnostic = $"Feeds: '{source}', 'https://unconfigured.example.com/feed#section'";

        var result = PackageSourceRedactor.RedactDiagnosticOutput(diagnostic, [source]);

        Assert.Equal("Feeds: 'https://configured.example.com/feed', 'https://unconfigured.example.com/feed'", result);
    }
}
