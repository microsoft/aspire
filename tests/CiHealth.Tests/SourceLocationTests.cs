// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.TestTools;
using Xunit;

namespace CiHealth.Tests;

public class SourceLocationTests
{
    [Fact]
    public void ExplicitGitHubLocationPreservesLaneAndSnapshotIdentity()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "config.json");
            var config = Config();
            File.WriteAllText(path, config.ToJsonString());
            var original = SeedConfig.Read(path);
            config["sources"]![0]!["url"] = "https://github.com/Microsoft/Aspire/";
            File.WriteAllText(path, config.ToJsonString());
            var explicitUrl = SeedConfig.Read(path, "https://github.com/microsoft/aspire");

            Assert.True(JsonNode.DeepEquals(original.Identity(), explicitUrl.Identity()));
            Assert.Equal(original.Sources[0].ForBranch("main"), explicitUrl.Sources[0].ForBranch("main"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("https://dev.azure.com/org/project")]
    [InlineData("https://dev.azure.com/org/project/_build?definitionId=123")]
    [InlineData("https://dev.azure.com/org/project/_build/results?buildId=456")]
    [InlineData("https://dev.azure.com/org/project/_build?definitionId=123&_a=summary")]
    [InlineData("https://dev.azure.com/org/project/_build/results?view=results&buildId=456")]
    public async Task RecognizesAzureUrlsButRejectsCollectionBeforeRemoteLookup(string url)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "config.json");
            var config = Config();
            config["sources"]![0] = new JsonObject { ["provider"] = "azure-devops", ["url"] = url };
            File.WriteAllText(path, config.ToJsonString());
            const string notSupported = "Azure DevOps collection is not supported yet.";
            Assert.Equal(notSupported, Assert.Throws<InvalidDataException>(() => SeedConfig.Read(path)).Message);

            File.WriteAllText(path, Config().ToJsonString());
            var output = Path.Combine(directory.FullName, "snapshot");
            var receipt = Path.Combine(directory.FullName, "receipt.json");
            var result = await ProcessRunner.RunAsync(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                [typeof(Program).Assembly.Location, "collect", "--config", path, "--out-dir", output, "--remote",
                 Path.Combine(directory.FullName, "missing.git"), "--diagnostics-file", receipt, "--source-url", url],
                directory.FullName, new Dictionary<string, string> { ["GITHUB_ACTIONS"] = "false" },
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, result.ExitCode);
            var failure = JsonNode.Parse(File.ReadAllText(receipt))!;
            Assert.Equal("configuration", failure["stage"]!.GetValue<string>());
            Assert.Equal(notSupported, failure["message"]!.GetValue<string>());
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("build_id", "/_build/results?buildId=123", 123, null)]
    [InlineData("definition_id", "/_build?definitionId=123", null, 123)]
    public void FullUrlAndScopedNumericIdResolveToTheSameAzureTarget(string idField, string suffix, int? buildId, int? definitionId)
    {
        var url = SourceLocation.ReadAzure(new JsonObject { ["url"] = "https://dev.azure.com/org/Project%20Name" + suffix });
        var configured = SourceLocation.ReadAzure(new JsonObject
        {
            ["organization"] = "org", ["project"] = "Project Name", [idField] = 123,
        });

        Assert.Equal(new SourceLocation.AzureLocation("org", "Project Name", buildId, definitionId), url);
        Assert.Equal(url, configured);
    }

    [Fact]
    public void ScopedAzureConfigValidatesBeforeReportingThatCollectionIsUnsupported()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "config.json");
            var config = Config();
            var source = new JsonObject { ["provider"] = "azure-devops", ["organization"] = "org", ["project"] = "project", ["build_id"] = 123 };
            config["sources"]![0] = source;
            File.WriteAllText(path, config.ToJsonString());
            Assert.Equal("Azure DevOps collection is not supported yet.", Assert.Throws<InvalidDataException>(() => SeedConfig.Read(path)).Message);

            source["definition_id"] = 123;
            File.WriteAllText(path, config.ToJsonString());
            Assert.Contains("at most one build_id or definition_id", Assert.Throws<InvalidDataException>(() => SeedConfig.Read(path)).Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("https://example.invalid/microsoft/aspire", "github-actions")]
    [InlineData("https://github.com/radical/aspire", "github-actions")]
    [InlineData("https://user:fixture@github.com/microsoft/aspire", "github-actions")]
    [InlineData("https://github.com/microsoft/aspire?fixture", "github-actions")]
    [InlineData("https://dev.azure.com/org/project", "github-actions")]
    [InlineData("https://dev.azure.com/org/project/_build?definitionId=0", "azure-devops")]
    [InlineData("https://dev.azure.com/org/project/_build?definitionId=1&definitionId=2", "azure-devops")]
    [InlineData("https://dev.azure.com/org/project/_build/results?definitionId=123", "azure-devops")]
    [InlineData("https://dev.azure.com/org/project/_build/results?buildId=2147483648", "azure-devops")]
    public void RejectsUnsupportedOrCredentialBearingLocationsWithoutEchoingTheInput(string url, string provider)
    {
        var error = Assert.Throws<InvalidDataException>(() => SourceLocation.Validate(url, provider));
        Assert.False(error.Message.Contains(url, StringComparison.Ordinal));
        Assert.NotEqual("Azure DevOps collection is not supported yet.", error.Message);
    }

    private static JsonObject Config() => JsonNode.Parse("""
        {
          "schema_version": 1,
          "repository": "microsoft/aspire",
          "primary_lane": { "source": "ci", "branch": "main" },
          "diagnostics_lane": { "source": "ci", "branch": "main" },
          "pr_ci": { "workflow": "ci.yml" },
          "sources": [
            { "id": "ci", "provider": "github-actions", "workflow": "ci.yml", "event": "push", "branches": ["main"] }
          ]
        }
        """)!.AsObject();
}
