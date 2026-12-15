#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The repository Directory.Packages.props doesn't pin xunit.v3, so take its version from eng/Versions.props.
#:property ManagePackageVersionsCentrally=false
#:package xunit.v3@$(XunitV3Version)
#:ref ../detect.cs

using System.Text.Json.Nodes;
using Xunit;

public sealed class DetectTests
{
    [Fact]
    public async Task SelectsLatestPatchAndNewestSdk()
    {
        var result = await DetectAsync(
            RepoFiles(runtime10: "10.0.16", sdk10: "10.0.405", runtime11: "11.0.1", sdk11: "11.0.101"),
            new()
            {
                [10] = Metadata("10.0.17", "10.0.406", "10.0.118"),
                // A newer feature band is preferred over the current band's patch.
                [11] = Metadata("11.0.2", "11.0.102", "11.0.200", "12.0.100"),
            });

        Assert.True(result.NeedsUpdate);
        Assert.Collection(result.Lines,
            line => AssertLine(line, 10, "previous", "10.0.16", "10.0.17", "10.0.405", "10.0.406"),
            line => AssertLine(line, 11, "current", "11.0.1", "11.0.2", "11.0.101", "11.0.200"));
    }

    [Fact]
    public async Task ReportsNoUpdateWhenPinsAreCurrent()
    {
        var result = await DetectAsync(
            RepoFiles(runtime10: "10.0.16", sdk10: "10.0.405", runtime11: "11.0.1", sdk11: "11.0.101"),
            new()
            {
                [10] = Metadata("10.0.16", "10.0.405", "10.0.116"),
                [11] = Metadata("11.0.1", "11.0.101"),
            });

        Assert.False(result.NeedsUpdate);
        Assert.All(result.Lines, line => Assert.False(line.NeedsUpdate));
    }

    [Fact]
    public async Task SkipsPrereleaseSdkLine()
    {
        var result = await DetectAsync(
            RepoFiles(runtime10: "10.0.16", sdk10: "10.0.405", runtime11: "11.0.1", sdk11: "12.0.100-preview.1.26101.1"),
            new() { [10] = Metadata("10.0.17", "10.0.406") });

        AssertLine(Assert.Single(result.Lines), 10, "previous", "10.0.16", "10.0.17", "10.0.405", "10.0.406");
    }

    [Fact]
    public async Task RejectsMetadataWithoutStableLatestRelease()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => DetectAsync(
            RepoFiles(runtime10: "10.0.16", sdk10: "10.0.405", runtime11: "11.0.1", sdk11: "11.0.101"),
            new()
            {
                [10] = Metadata("10.0.16", "10.0.405"),
                [11] = Metadata("11.0.2-rc.1", "11.0.102"),
            }));

        Assert.Equal("Release metadata for .NET 11 has no stable latest release.", error.Message);
    }

    private static async Task<DetectionResult> DetectAsync(Dictionary<string, string> files, Dictionary<int, JsonNode> metadata)
    {
        var repo = Directory.CreateTempSubdirectory("dotnet-servicing-detect-");
        try
        {
            foreach (var (path, text) in files)
            {
                var fullPath = Path.Combine(repo.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, text);
            }

            return await ServicingDetector.DetectAsync(repo.FullName, major => Task.FromResult<JsonNode?>(metadata[major]));
        }
        finally
        {
            repo.Delete(recursive: true);
        }
    }

    private static void AssertLine(ServicingTarget line, int major, string kind, string currentRuntime, string targetRuntime, string currentSdk, string targetSdk)
    {
        Assert.Equal(major, line.Major);
        Assert.Equal(kind, line.Kind);
        Assert.Equal(currentRuntime, line.CurrentRuntime);
        Assert.Equal(targetRuntime, line.TargetRuntime);
        Assert.Equal(currentSdk, line.CurrentSdk);
        Assert.Equal(targetSdk, line.TargetSdk);
        Assert.True(line.NeedsUpdate);
    }

    private static Dictionary<string, string> RepoFiles(string runtime10, string sdk10, string runtime11, string sdk11) => new()
    {
        ["eng/Versions.props"] = $"""
            <Project>
              <PropertyGroup>
                <DotNetRuntimeNet10VersionForTesting>{runtime10}</DotNetRuntimeNet10VersionForTesting>
                <DotNetSdkNet10VersionForTesting>{sdk10}</DotNetSdkNet10VersionForTesting>
                <SystemTextJsonNet10Version>{runtime10}</SystemTextJsonNet10Version>
                <SystemTextJsonVersion>{runtime11}</SystemTextJsonVersion>
              </PropertyGroup>
            </Project>
            """,
        ["global.json"] = $$"""{ "sdk": { "version": "{{sdk11}}" }, "tools": { "dotnet": "{{sdk11}}" } }""",
    };

    private static JsonObject Metadata(string latest, params string[] sdks) => new()
    {
        ["latest-release"] = latest,
        ["releases"] = new JsonArray(new JsonObject
        {
            ["release-version"] = latest,
            ["release-date"] = "2027-01-12",
            ["security"] = true,
            ["sdks"] = new JsonArray([.. sdks.Select(sdk => (JsonNode)new JsonObject { ["version"] = sdk })]),
        }),
    };
}
