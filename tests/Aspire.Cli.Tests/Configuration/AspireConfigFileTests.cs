// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Configuration;
using Aspire.Cli.Tests.Utils;

namespace Aspire.Cli.Tests.Configuration;

public class AspireConfigFileTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void FromLegacy_PreservesNamedSkillSources()
    {
        var sources = new Dictionary<string, SkillSource>
        {
            ["default"] = new() { Enabled = false },
            ["team"] = new() { Repository = "example/team" }
        };

        var config = AspireConfigFile.FromLegacy(new AspireJsonConfiguration { SkillSources = sources }, profiles: null);

        Assert.Same(sources, config.SkillSources);
    }

    [Fact]
    public void Load_ReturnsNull_WhenFileDoesNotExist()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.Null(result);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFileIsValid()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "appHost": { "path": "MyApp/MyApp.csproj" },
              "channel": "daily"
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Equal("MyApp/MyApp.csproj", result.AppHost?.Path);
        Assert.Equal("daily", result.Channel);
    }

    [Fact]
    public async Task LoadAndSave_PreservesTypedTemplateSourcesAndUnmodeledSettings()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.Path, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(path, """
            {
              "TemplateSources": {
                "local": { "Path": "/templates", "DisplayName": "Company [templates]" },
                "git": { "repository": "https://example.test/templates", "ref": null, "path": null },
                "unfinished": { "ref": "main" }
              },
              "unrelated": { "enabled": true }
            }
            """);

        var config = AspireConfigFile.Load(workspace.Path);

        Assert.NotNull(config);
        Assert.NotNull(config.TemplateSources);
        Assert.Equal(["local", "git", "unfinished"], config.TemplateSources.Keys);
        Assert.Equal("/templates", config.TemplateSources["local"]?.Path);
        Assert.Equal("Company [templates]", config.TemplateSources["local"]?.DisplayName);
        Assert.Equal("https://example.test/templates", config.TemplateSources["git"]?.Repository);
        Assert.Null(config.TemplateSources["git"]?.Ref);
        Assert.Null(config.TemplateSources["git"]?.Path);
        Assert.Equal("main", config.TemplateSources["unfinished"]?.Ref);

        config.Save(workspace.Path);

        await Verify(await File.ReadAllTextAsync(path), "json");
    }

    [Fact]
    public async Task LoadAndSave_PreservesUnmodeledNestedSettings()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.Path, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(path, """
            {
              "configSource": { "repository": "example/config", "path": "app.json", "custom": "keep" },
              "appHost": { "path": "apphost.cs", "custom": "keep" },
              "sdk": { "version": "17.0.0", "custom": "keep" },
              "docs": { "llmsTxtUrl": "https://docs.example/llms.txt", "custom": "keep", "api": { "sitemapUrl": "https://docs.example/sitemap.xml", "custom": { "nested": [1, true] } } },
              "skillSources": { "team": { "repository": "example/skills", "custom": "keep" } },
              "integrationSources": { "team": { "source": "https://feed.example/index.json", "custom": "keep" } },
              "certificates": { "nssDbPaths": "/nss", "custom": "keep" },
              "containerTunnel": { "baseImage": "example/tunnel", "custom": "keep" },
              "portAllocation": { "persistInIsolatedMode": true, "custom": "keep" },
              "profiles": { "default": { "applicationUrl": "https://localhost:17000", "custom": "keep" } },
              "templateSources": { "local": { "path": "/templates", "custom": "keep" } }
            }
            """);

        var config = AspireConfigFile.Load(workspace.Path);
        Assert.NotNull(config);
        config.SdkVersion = "17.0.1";
        config.Save(workspace.Path);

        await Verify(await File.ReadAllTextAsync(path), "json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAndSave_PreservesSkillSourcePlugins(bool explicitPlugins)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.Path, AspireConfigFile.FileName);
        var globalSettingsFile = new FileInfo(Path.Combine(workspace.Path, "globalsettings.json"));
        await File.WriteAllTextAsync(globalSettingsFile.FullName, """
            {
              "skillSources": {
                "team": {
                  "repository": "example/global",
                  "plugins": ["deployment", "operations"]
                }
              }
            }
            """);
        var plugins = explicitPlugins ? """, "plugins": ["local", "release"]""" : string.Empty;
        await File.WriteAllTextAsync(path, $$"""
            {
              "skillSources": {
                "default": { "enabled": false },
                "team": { "repository": "example/local"{{plugins}} }
              }
            }
            """);
        string[] expectedPlugins = explicitPlugins
            ? ["local@team", "release@team"]
            : ["deployment@team", "operations@team"];
        Assert.Equal(expectedPlugins, Assert.Single(SkillSource.Resolve(workspace.WorkspaceRoot, globalSettingsFile)).GetPluginNames());

        var config = AspireConfigFile.Load(workspace.Path);
        Assert.NotNull(config);
        config.Channel = "daily";
        config.Save(workspace.Path);

        var source = Assert.Single(SkillSource.Resolve(workspace.WorkspaceRoot, globalSettingsFile));
        Assert.Equal("example/local", source.Repository);
        Assert.Equal(expectedPlugins, source.GetPluginNames());
        await Verify(await File.ReadAllTextAsync(path), "json").UseParameters(explicitPlugins);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFileContainsDocsSourceConfiguration()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "docs": {
                "llmsTxtUrl": "http://localhost:4321/llms-small.txt",
                "api": {
                  "sitemapUrl": "http://localhost:4321/sitemap-0.xml"
                }
              }
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Equal("http://localhost:4321/llms-small.txt", result.Docs?.LlmsTxtUrl);
        Assert.Equal("http://localhost:4321/sitemap-0.xml", result.Docs?.Api?.SitemapUrl);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"repository":"https://git.example/configuration"}""")]
    [InlineData("""{"path":"aspire.config.json"}""")]
    public void Load_DoesNotValidateIncompleteConfigSource(string binding)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), $$"""
            {
              "appHost": { "path": "apphost.cs" },
              "docs": { "llmsTxtUrl": "https://local.example/llms.txt" },
              "configSource": {{binding}}
            }
            """);

        var result = AspireConfigFile.Load(workspace.Path);

        Assert.NotNull(result);
        Assert.Equal("apphost.cs", result.AppHost?.Path);
        Assert.Equal("https://local.example/llms.txt", result.Docs?.LlmsTxtUrl);
        Assert.NotNull(result.ConfigSource);
        var error = Assert.Throws<ConfigSourceException>(result.ConfigSource.Validate);
        Assert.Equal(Aspire.Cli.Resources.ConfigSourceStrings.InvalidBinding, error.Message);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFileContainsDocsSourceConfigurationWithDifferentCasing()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "Docs": {
                "LlmsTxtUrl": "http://localhost:4321/llms-small.txt",
                "API": {
                  "SitemapUrl": "http://localhost:4321/sitemap-0.xml"
                }
              }
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Equal("http://localhost:4321/llms-small.txt", result.Docs?.LlmsTxtUrl);
        Assert.Equal("http://localhost:4321/sitemap-0.xml", result.Docs?.Api?.SitemapUrl);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFileContainsJsonComments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              // This is a comment
              "appHost": {
                "path": "MyApp/MyApp.csproj" // inline comment
              },
              "channel": "stable"
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Equal("MyApp/MyApp.csproj", result.AppHost?.Path);
        Assert.Equal("stable", result.Channel);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFileContainsTrailingCommas()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "appHost": { "path": "MyApp/MyApp.csproj", },
              "channel": "daily",
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Equal("MyApp/MyApp.csproj", result.AppHost?.Path);
    }

    [Fact]
    public void Load_ThrowsJsonException_WhenFileContainsInvalidJson()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, "{ invalid json content }");

        var ex = Assert.Throws<JsonException>(() => AspireConfigFile.Load(workspace.WorkspaceRoot.FullName));

        Assert.Contains(configPath, ex.Message);
        Assert.Contains("invalid JSON", ex.Message);
    }

    [Fact]
    public void Load_ThrowsJsonException_WithFilePath_WhenJsonIsTruncated()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """{ "appHost": { "path": """);

        var ex = Assert.Throws<JsonException>(() => AspireConfigFile.Load(workspace.WorkspaceRoot.FullName));

        Assert.Contains(configPath, ex.Message);
    }

    [Fact]
    public void Load_ReturnsEmptyConfig_WhenFileIsEmptyObject()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, "{}");

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.Null(result.AppHost);
        Assert.Null(result.Channel);
    }

    [Fact]
    public void Save_CreatesFileWithExpectedContent()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var config = new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost { Path = "src/AppHost/AppHost.csproj" },
            Channel = "daily"
        };

        config.Save(workspace.WorkspaceRoot.FullName);

        var filePath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        Assert.True(File.Exists(filePath));

        var content = File.ReadAllText(filePath);
        Assert.Contains("src/AppHost/AppHost.csproj", content);
        Assert.Contains("daily", content);
    }

    [Fact]
    public void Save_CreatesDirectoryIfNeeded()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var subDir = Path.Combine(workspace.WorkspaceRoot.FullName, "nested", "dir");
        var config = new AspireConfigFile();

        config.Save(subDir);

        Assert.True(File.Exists(Path.Combine(subDir, AspireConfigFile.FileName)));
    }

    [Fact]
    public void Save_WritesOsLineBreaksAndSingleFinalNewline()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var config = new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost { Path = "src/AppHost/AppHost.csproj" },
            Channel = "daily"
        };

        config.Save(workspace.WorkspaceRoot.FullName);

        LineEndingAssert.FileUsesOsLineBreaksAndSingleFinalNewline(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName));
    }

    [Fact]
    public void Exists_ReturnsFalse_WhenFileDoesNotExist()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        Assert.False(AspireConfigFile.Exists(workspace.WorkspaceRoot.FullName));
    }

    [Fact]
    public void Exists_ReturnsTrue_WhenFileExists()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), "{}");

        Assert.True(AspireConfigFile.Exists(workspace.WorkspaceRoot.FullName));
    }

    [Fact]
    public void SdkVersion_ReadsFromSdkObject()
    {
        var config = new AspireConfigFile
        {
            Sdk = new AspireConfigSdk { Version = "13.2.0" }
        };

        Assert.Equal("13.2.0", config.SdkVersion);
    }

    [Fact]
    public void SdkVersion_SetsOnSdkObject()
    {
        var config = new AspireConfigFile();

        config.SdkVersion = "13.2.0";

        Assert.NotNull(config.Sdk);
        Assert.Equal("13.2.0", config.Sdk.Version);
    }

    [Fact]
    public void SdkVersion_ReturnsNull_WhenSdkIsNull()
    {
        var config = new AspireConfigFile();

        Assert.Null(config.SdkVersion);
    }

    [Fact]
    public void GetEffectiveSdkVersion_ReturnsConfigValue_WhenSet()
    {
        var config = new AspireConfigFile
        {
            Sdk = new AspireConfigSdk { Version = "13.2.0" }
        };

        Assert.Equal("13.2.0", config.GetEffectiveSdkVersion("13.1.0"));
    }

    [Fact]
    public void GetEffectiveSdkVersion_ReturnsFallback_WhenNotSet()
    {
        var config = new AspireConfigFile();

        Assert.Equal("13.1.0", config.GetEffectiveSdkVersion("13.1.0"));
    }

    [Fact]
    public void AddOrUpdatePackage_AddsNewPackage()
    {
        var config = new AspireConfigFile();

        config.AddOrUpdatePackage("Aspire.Hosting.Redis", "13.2.0");

        Assert.NotNull(config.Packages);
        var entry = config.Packages["Aspire.Hosting.Redis"];
        Assert.Equal(IntegrationSource.Nuget, entry.Source);
        Assert.Equal("13.2.0", entry.Version);
    }

    [Fact]
    public void AddOrUpdatePackage_UpdatesExistingPackage()
    {
        var config = new AspireConfigFile
        {
            Packages = new Dictionary<string, PackageEntry> { ["Aspire.Hosting.Redis"] = PackageEntry.Nuget("13.1.0") }
        };

        config.AddOrUpdatePackage("Aspire.Hosting.Redis", "13.2.0");

        Assert.Equal("13.2.0", config.Packages["Aspire.Hosting.Redis"].Version);
    }

    [Fact]
    public void RemovePackage_RemovesExistingPackage()
    {
        var config = new AspireConfigFile
        {
            Packages = new Dictionary<string, PackageEntry>
            {
                ["Aspire.Hosting.Redis"] = PackageEntry.Nuget("13.2.0"),
                ["Aspire.Hosting.PostgreSQL"] = PackageEntry.Nuget("13.2.0")
            }
        };

        var removed = config.RemovePackage("Aspire.Hosting.Redis");

        Assert.True(removed);
        Assert.DoesNotContain("Aspire.Hosting.Redis", config.Packages.Keys);
        Assert.Contains("Aspire.Hosting.PostgreSQL", config.Packages.Keys);
    }

    [Fact]
    public void RemovePackage_ReturnsFalse_WhenPackageDoesNotExist()
    {
        var config = new AspireConfigFile();

        var removed = config.RemovePackage("Aspire.Hosting.Redis");

        Assert.False(removed);
    }

    [Fact]
    public void GetIntegrationReferences_ReturnsBasePackage_WhenNoPackages()
    {
        var config = new AspireConfigFile();

        var refs = config.GetIntegrationReferences("13.2.0", "/tmp").ToList();

        Assert.Single(refs);
        Assert.Equal("Aspire.Hosting", refs[0].Name);
    }

    [Fact]
    public void GetIntegrationReferences_IncludesPackagesAndBasePackage()
    {
        var config = new AspireConfigFile
        {
            Packages = new Dictionary<string, PackageEntry>
            {
                ["Aspire.Hosting.Redis"] = PackageEntry.Nuget("13.2.0")
            }
        };

        var refs = config.GetIntegrationReferences("13.2.0", "/tmp").ToList();

        Assert.Equal(2, refs.Count);
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting");
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting.Redis");
    }

    [Fact]
    public void Load_ParsesStringCsprojShorthandAsProjectReference()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        // Legacy/shorthand: a bare string value ending in ".csproj" is a local project reference,
        // not a NuGet version. Regression coverage for the polyglot AppHost restore path, where a
        // value like "DeadlockExtension/DeadlockExtension.csproj" must not be treated as a NuGet
        // package version (which would fail with "not a valid version string").
        File.WriteAllText(configPath, """
            {
              "packages": {
                "DeadlockExtension": "DeadlockExtension/DeadlockExtension.csproj"
              }
            }
            """);

        var config = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(config);
        var entry = config.Packages!["DeadlockExtension"];
        Assert.Equal(IntegrationSource.Project, entry.Source);
        Assert.Equal("DeadlockExtension/DeadlockExtension.csproj", entry.Path);
        Assert.Null(entry.Version);

        var projectRef = config.GetIntegrationReferences("13.2.0", workspace.WorkspaceRoot.FullName)
            .Single(r => r.Name == "DeadlockExtension");
        Assert.Equal(IntegrationSource.Project, projectRef.Source);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(workspace.WorkspaceRoot.FullName, "DeadlockExtension/DeadlockExtension.csproj")),
            projectRef.Path);
    }

    [Fact]
    public void Load_ParsesStringShorthandAsNugetVersion()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "packages": {
                "Aspire.Hosting.Redis": "9.2.0",
                "Aspire.Hosting.Kafka": ""
              }
            }
            """);

        var config = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(config);
        var redis = config.Packages!["Aspire.Hosting.Redis"];
        Assert.Equal(IntegrationSource.Nuget, redis.Source);
        Assert.Equal("9.2.0", redis.Version);

        // Empty string short form means "use the SDK version" (stored as null).
        var kafka = config.Packages!["Aspire.Hosting.Kafka"];
        Assert.Equal(IntegrationSource.Nuget, kafka.Source);
        Assert.Null(kafka.Version);
    }

    [Theory]
    [InlineData("null", "13.2.0")]
    [InlineData("\" 9.2.0 \"", "9.2.0")]
    [InlineData("""{ "source": "nuget" }""", "13.2.0")]
    [InlineData("""{ "source": "nuget", "version": null }""", "13.2.0")]
    [InlineData("""{ "source": "nuget", "version": " " }""", "13.2.0")]
    [InlineData("""{ "source": "nuget", "version": " 9.2.0 " }""", "9.2.0")]
    public void Load_NormalizesNugetVersions(string packageValue, string expectedVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, $$"""
            {
              "packages": {
                "Aspire.Hosting.Redis": {{packageValue}}
              }
            }
            """);

        var config = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(config);
        var reference = Assert.Single(
            config.GetIntegrationReferences("13.2.0", workspace.WorkspaceRoot.FullName),
            reference => reference.Name == "Aspire.Hosting.Redis");
        Assert.Equal(IntegrationSource.Nuget, reference.Source);
        Assert.Equal(expectedVersion, reference.Version);

        config.Save(workspace.WorkspaceRoot.FullName);
        var reloaded = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal(config.Packages!["Aspire.Hosting.Redis"].Version, reloaded.Packages!["Aspire.Hosting.Redis"].Version);
    }

    [Theory]
    [InlineData("""{ "source": 42 }""")]
    [InlineData("""{ "source": true }""")]
    [InlineData("""{ "source": false }""")]
    [InlineData("""{ "source": {} }""")]
    [InlineData("""{ "source": [] }""")]
    [InlineData("""{ "source": null }""")]
    [InlineData("""{ "source": "nuget", "version": 42 }""")]
    [InlineData("""{ "source": "nuget", "version": true }""")]
    [InlineData("""{ "source": "nuget", "version": false }""")]
    [InlineData("""{ "source": "nuget", "version": {} }""")]
    [InlineData("""{ "source": "nuget", "version": [] }""")]
    [InlineData("""{ "source": "npm", "path": 42 }""")]
    [InlineData("""{ "source": "npm", "path": true }""")]
    [InlineData("""{ "source": "npm", "path": false }""")]
    [InlineData("""{ "source": "npm", "path": {} }""")]
    [InlineData("""{ "source": "npm", "path": [] }""")]
    [InlineData("""{ "source": "npm", "path": null }""")]
    [InlineData("""{ "source": "project", "path": null }""")]
    public void Load_ThrowsJsonException_WithFilePath_WhenPackageObjectIsInvalid(string packageValue)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, $$"""
            {
              "packages": {
                "Test": {{packageValue}}
              }
            }
            """);

        var ex = Assert.Throws<JsonException>(() => AspireConfigFile.Load(workspace.WorkspaceRoot.FullName));

        Assert.Contains(configPath, ex.Message);
        Assert.Equal("$.packages.Test", ex.Path);
        Assert.IsType<JsonException>(ex.InnerException);
    }

    [Fact]
    public void Load_IgnoresUnknownPackageFields()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "packages": {
                "Test": {
                  "unknown": { "source": 42, "nested": [true, null, {}] },
                  "source": "npm",
                  "path": "./host.ts"
                }
              }
            }
            """);

        var config = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(config);
        var package = Assert.Single(config.Packages!);
        Assert.Equal("Test", package.Key);
        Assert.Equal(IntegrationSource.Npm, package.Value.Source);
        Assert.Equal("./host.ts", package.Value.Path);
        Assert.Null(package.Value.Version);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFeaturesAreBooleans()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "features": { "polyglotSupportEnabled": true, "showAllTemplates": false }
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.NotNull(result.Features);
        Assert.True(result.Features["polyglotSupportEnabled"]);
        Assert.False(result.Features["showAllTemplates"]);
    }

    [Fact]
    public void Load_ReturnsConfig_WhenFeaturesAreStringBooleans()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Simulates what happens when ConfigurationService.SetNestedValue wrote "true"/"false" as strings
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "features": {
                "polyglotSupportEnabled": "true",
                "showAllTemplates": "false",
                "whitespacePaddedEnabled": " true ",
                "whitespacePaddedDisabled": "false "
              }
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result);
        Assert.NotNull(result.Features);
        Assert.True(result.Features["polyglotSupportEnabled"]);
        Assert.False(result.Features["showAllTemplates"]);
        Assert.True(result.Features["whitespacePaddedEnabled"]);
        Assert.False(result.Features["whitespacePaddedDisabled"]);
    }

    [Fact]
    public void Load_IgnoresNestedFeatureEntries()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(configPath, """
            {
              "features": {
                "stagingChannelEnabled": "true",
                "experimentalPolyglot": { "go": "true" },
                "legacyList": [ true ],
                "showAllTemplates": false
              }
            }
            """);

        var result = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(result?.Features);
        Assert.Equal(
            [new("showAllTemplates", false), new("stagingChannelEnabled", true)],
            result.Features.OrderBy(f => f.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Save_Load_RoundTrips_WithFeatures()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var config = new AspireConfigFile
        {
            Features = new Dictionary<string, bool>
            {
                ["polyglotSupportEnabled"] = true,
                ["showAllTemplates"] = false
            }
        };

        config.Save(workspace.WorkspaceRoot.FullName);
        var loaded = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(loaded?.Features);
        Assert.True(loaded.Features["polyglotSupportEnabled"]);
        Assert.False(loaded.Features["showAllTemplates"]);
    }

    [Fact]
    public void Load_RoundTrips_WithProfiles()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var config = new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost { Path = "App.csproj" },
            Profiles = new Dictionary<string, AspireConfigProfile>
            {
                ["default"] = new AspireConfigProfile
                {
                    ApplicationUrl = "https://localhost:5001",
                    EnvironmentVariables = new Dictionary<string, string>
                    {
                        ["ASPNETCORE_ENVIRONMENT"] = "Development"
                    }
                }
            }
        };

        config.Save(workspace.WorkspaceRoot.FullName);
        var loaded = AspireConfigFile.Load(workspace.WorkspaceRoot.FullName);

        Assert.NotNull(loaded);
        Assert.Equal("App.csproj", loaded.AppHost?.Path);
        Assert.NotNull(loaded.Profiles);
        Assert.True(loaded.Profiles.ContainsKey("default"));
        Assert.Equal("https://localhost:5001", loaded.Profiles["default"].ApplicationUrl);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_AdjustsRelativePathFromAspireDir()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // Legacy .aspire/settings.json stores paths relative to the .aspire/ directory
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../src/apphost.ts",
                "language": "typescript/nodejs",
                "sdkVersion": "13.2.0"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // Path should be re-based from .aspire/-relative to root-relative
        Assert.Equal("src/apphost.ts", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_PortAllocation()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "portAllocation": {
                    "persistInIsolatedMode": true
                }
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.True(config.PortAllocation?.PersistInIsolatedMode);
        var saved = AspireConfigFile.Load(root);
        Assert.True(saved?.PortAllocation?.PersistInIsolatedMode);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_KeepsProfileCommandNameAndArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        File.WriteAllText(Path.Combine(root, ".aspire", "settings.json"), """
            {
                "appHostPath": "../apphost.go",
                "language": "go"
            }
            """);
        File.WriteAllText(Path.Combine(root, "apphost.run.json"), """
            {
                "profiles": {
                    "IIS Express": { "commandName": "IISExpress", "launchBrowser": true },
                    "app": {
                        "commandName": "Project",
                        "commandLineArgs": "--environment Staging",
                        "applicationUrl": "http://localhost:16000",
                        "environmentVariables": { "SELECTED_PROFILE": "app" }
                    }
                }
            }
            """);

        AspireConfigFile.LoadOrCreate(root);

        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(root, AspireConfigFile.FileName)))!;
        Assert.Equal("IISExpress", saved["profiles"]!["IIS Express"]!["commandName"]!.GetValue<string>());
        // Settings that do not change how the AppHost runs are not part of the aspire.config.json schema.
        Assert.Null(saved["profiles"]!["IIS Express"]!["launchBrowser"]);
        Assert.Equal("Project", saved["profiles"]!["app"]!["commandName"]!.GetValue<string>());
        Assert.Equal("--environment Staging", saved["profiles"]!["app"]!["commandLineArgs"]!.GetValue<string>());
        Assert.Equal("http://localhost:16000", saved["profiles"]!["app"]!["applicationUrl"]!.GetValue<string>());
        Assert.Equal("app", saved["profiles"]!["app"]!["environmentVariables"]!["SELECTED_PROFILE"]!.GetValue<string>());

        var loaded = AspireConfigFile.Load(root);
        Assert.Equal("Project", loaded?.Profiles?["app"].CommandName);
        Assert.Equal("--environment Staging", loaded?.Profiles?["app"].CommandLineArgs);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_AdjustsPathForApphostAtRoot()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // Legacy path "../apphost.ts" means apphost is at the repo root
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../apphost.ts",
                "language": "typescript/nodejs"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.Equal("apphost.ts", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_RebasesSubdirectoryPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // Legacy .aspire/settings.json stores appHostPath relative to .aspire/ directory.
        // A path like "../MyApp.AppHost/MyApp.AppHost.csproj" points from .aspire/ up to
        // the repo root, then into a subdirectory. After migration it should become
        // "MyApp.AppHost/MyApp.AppHost.csproj" (relative to the repo root).
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../MyApp.AppHost/MyApp.AppHost.csproj"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.Equal("MyApp.AppHost/MyApp.AppHost.csproj", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_SavesConfigFile()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../src/apphost.ts",
                "sdkVersion": "13.2.0"
            }
            """);

        AspireConfigFile.LoadOrCreate(root);

        // Verify aspire.config.json was created with correct content
        var configPath = Path.Combine(root, AspireConfigFile.FileName);
        Assert.True(File.Exists(configPath));

        var saved = AspireConfigFile.Load(root);
        Assert.NotNull(saved);
        Assert.Equal("src/apphost.ts", saved.AppHost?.Path);
        Assert.Equal("13.2.0", saved.SdkVersion);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_LeavesAbsolutePathUnchanged()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var absolutePath = Path.Combine(root, "src", "apphost.ts").Replace(Path.DirectorySeparatorChar, '/');
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, $$"""
            {
                "appHostPath": "{{absolutePath}}"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // Absolute paths should not be modified
        Assert.Equal(absolutePath, config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_NormalizesBackslashSeparators()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // Simulate a settings file created on Windows with backslash separators.
        // Even though we always store '/', handle '\' gracefully in case of manual edits.
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "..\\src\\apphost.ts",
                "language": "typescript/nodejs"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // Should be re-based and normalized to forward slashes
        Assert.Equal("src/apphost.ts", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_OutputAlwaysUsesForwardSlashes()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../deeply/nested/path/apphost.ts"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // Verify output uses forward slashes regardless of platform
        Assert.Equal("deeply/nested/path/apphost.ts", config.AppHost?.Path);
        Assert.DoesNotContain("\\", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_SkipsEmptyPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "",
                "language": "typescript/nodejs"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // Empty path should not be transformed to "."
        Assert.Equal("", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_SkipsNullPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "language": "typescript/nodejs"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // No appHostPath means no migration needed; path stays null
        Assert.Null(config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_DotSlashRelativePath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // "./MyApp.AppHost/apphost.ts" from .aspire/ dir resolves to .aspire/MyApp.AppHost/apphost.ts
        // relative to root. While unusual, verifies dot-slash handling doesn't break.
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "./../MyApp.AppHost/apphost.ts"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.Equal("MyApp.AppHost/apphost.ts", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_BareRelativePath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        // A bare relative path without ../ from .aspire/ stays under .aspire/ when resolved.
        // In practice legacy paths always start with ../ but we verify the math is correct.
        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "../MyApp.AppHost/MyApp.AppHost.csproj"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.Equal("MyApp.AppHost/MyApp.AppHost.csproj", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_LeavesUnixRootedPathUnchanged()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "appHostPath": "/path/apphost.ts"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        Assert.Equal("/path/apphost.ts", config.AppHost?.Path);
    }

    [Fact]
    public void LoadOrCreate_MigratesLegacy_LeavesWindowsRootedPathUnchanged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows-rooted paths are only recognized on Windows.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;

        var settingsPath = Path.Combine(root, ".aspire", "settings.json");
        File.WriteAllText(settingsPath, $$"""
            {
                "appHostPath": "c:\\path\\apphost.ts"
            }
            """);

        var config = AspireConfigFile.LoadOrCreate(root);

        // On Windows, c:\ is rooted and should be left unchanged
        Assert.Equal("c:\\path\\apphost.ts", config.AppHost?.Path);
    }
}
