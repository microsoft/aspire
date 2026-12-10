// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Cli.Configuration;
using Aspire.Cli.Scaffolding;
using Aspire.Cli.Projects;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Telemetry;
using Aspire.TypeSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Scaffolding;

public class ScaffoldingServiceTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScaffoldAsync_OverwritesMatchingFilesOnlyWithConsent(bool overwrite)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostPath = Path.Combine(workspace.Path, "apphost.mts");
        await File.WriteAllTextAsync(appHostPath, "Original AppHost");
        var unrelatedFile = Path.Combine(workspace.Path, "existing.txt");
        await File.WriteAllTextAsync(unrelatedFile, "Keep me");
        var service = CreateScaffoldingService(workspace, s_typeScriptLanguage, preparationSucceeds: true, dependencyExitCode: 0);

        var result = await service.ScaffoldAsync(
            new ScaffoldContext(s_typeScriptLanguage, workspace.WorkspaceRoot)
            {
                OverwriteExistingFiles = overwrite
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(overwrite, result);
        Assert.Equal(overwrite ? "Generated AppHost" : "Original AppHost", await File.ReadAllTextAsync(appHostPath));
        Assert.Equal("Keep me", await File.ReadAllTextAsync(unrelatedFile));
    }

    [Theory]
    [InlineData(KnownLanguageId.TypeScript, false, false)]
    [InlineData(KnownLanguageId.TypeScript, true, false)]
    [InlineData(KnownLanguageId.Go, false, false)]
    [InlineData(KnownLanguageId.Go, true, false)]
    [InlineData(KnownLanguageId.TypeScript, false, true)]
    [InlineData(KnownLanguageId.TypeScript, true, true)]
    [InlineData(KnownLanguageId.TypeScriptAlias, false, false)]
    [InlineData(KnownLanguageId.TypeScriptAlias, true, false)]
    public async Task ScaffoldAsync_ReappliesTemplateToConfiguredAppHost(string languageId, bool nested, bool legacyFileName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var language = DefaultLanguageDiscovery.AllLanguages.Single(language => language.LanguageId.Value ==
            (languageId == KnownLanguageId.TypeScriptAlias ? KnownLanguageId.TypeScript : languageId));
        var scaffoldDirectory = nested ? workspace.CreateDirectory("aspire-apphost") : workspace.WorkspaceRoot;
        var appHostPath = Path.Combine(scaffoldDirectory.FullName, language.AppHostFileName!);
        var originalPath = legacyFileName ? Path.Combine(scaffoldDirectory.FullName, "apphost.ts") : appHostPath;
        await File.WriteAllTextAsync(originalPath, "Original AppHost");
        var packageFileName = language.LanguageId.Value == KnownLanguageId.TypeScript ? "package.json" : "go.mod";
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, packageFileName), language.LanguageId.Value == KnownLanguageId.TypeScript ? "{}" : "module existing");
        new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost
            {
                Path = Path.GetRelativePath(workspace.Path, originalPath).Replace('\\', '/'),
                Language = languageId
            }
        }.Save(workspace.Path);
        var service = CreateScaffoldingService(workspace, language, preparationSucceeds: true, dependencyExitCode: 0);

        Assert.True(await service.ScaffoldAsync(
            new ScaffoldContext(language, workspace.WorkspaceRoot) { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        Assert.Equal("Generated AppHost", await File.ReadAllTextAsync(appHostPath));
        Assert.Equal(Path.GetRelativePath(workspace.Path, appHostPath).Replace('\\', '/'), AspireConfigFile.Load(workspace.Path)!.AppHost!.Path);
        Assert.Equal([appHostPath], Directory.GetFiles(workspace.Path, language.AppHostFileName!, SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ScaffoldAsync_ReappliesNestedTypeScriptAppHostWithoutRootManifest()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        workspace.CreateDirectory("aspire-apphost");
        const string appHostPath = "aspire-apphost/apphost.mts";
        new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost { Path = appHostPath, Language = s_typeScriptLanguage.LanguageId }
        }.Save(workspace.Path);
        var service = CreateScaffoldingService(workspace, s_typeScriptLanguage, preparationSucceeds: true, dependencyExitCode: 0);

        Assert.True(await service.ScaffoldAsync(
            new ScaffoldContext(s_typeScriptLanguage, workspace.WorkspaceRoot) { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        Assert.Equal("Generated AppHost", await File.ReadAllTextAsync(Path.Combine(workspace.Path, appHostPath)));
        Assert.Equal(appHostPath, AspireConfigFile.Load(workspace.Path)!.AppHost!.Path);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    public async Task ScaffoldAsync_ReapplicationCommitsConfigurationOnlyOnSuccess(bool preparationSucceeds, int dependencyExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var language = s_typeScriptLanguage with { DefaultHostingPackages = ["Aspire.Hosting.Test"] };
        new AspireConfigFile
        {
            SdkVersion = "1.0.0",
            Channel = "stable",
            AppHost = new AspireConfigAppHost { Path = "apphost.mts", Language = language.LanguageId }
        }.Save(workspace.Path);
        var configPath = Path.Combine(workspace.Path, AspireConfigFile.FileName);
        var original = await File.ReadAllTextAsync(configPath);
        var service = CreateScaffoldingService(workspace, language, preparationSucceeds, dependencyExitCode);

        var result = await service.ScaffoldAsync(
            new ScaffoldContext(language, workspace.WorkspaceRoot, SdkVersion: "2.0.0", Channel: "daily") { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken);

        Assert.Equal(preparationSucceeds && dependencyExitCode == 0, result);
        if (result)
        {
            var config = AspireConfigFile.Load(workspace.Path)!;
            Assert.Equal("2.0.0", config.SdkVersion);
            Assert.Equal("daily", config.Channel);
            Assert.Equal(["Aspire.Hosting.Test"], config.Packages!.Keys);
        }
        else
        {
            Assert.Equal(original, await File.ReadAllTextAsync(configPath));
        }
    }

    [Theory]
    [InlineData("nested", KnownLanguageId.TypeScript)]
    [InlineData("nested", KnownLanguageId.Go)]
    [InlineData("config", KnownLanguageId.TypeScript)]
    [InlineData("generated-directory", KnownLanguageId.TypeScript)]
    [InlineData("generated-file", KnownLanguageId.TypeScript)]
    [InlineData("root-manifest", KnownLanguageId.TypeScript)]
    [SkipOnPlatform(TestPlatforms.Windows, "Unprivileged symbolic link creation is not reliably available on Windows.")]
    public async Task ScaffoldAsync_OverwriteRejectsLinksWithoutChangingExternalFiles(string linkKind, string languageId)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var outside = workspace.CreateDirectory("outside");
        var outsideFile = Path.Combine(outside.FullName, "sdk.ts");
        await File.WriteAllTextAsync(outsideFile, "{}");
        var language = DefaultLanguageDiscovery.AllLanguages.Single(language => language.LanguageId.Value == languageId);
        switch (linkKind)
        {
            case "nested":
                await File.WriteAllTextAsync(Path.Combine(output.FullName, languageId == KnownLanguageId.Go ? "go.mod" : "package.json"), "{}");
                Directory.CreateSymbolicLink(Path.Combine(output.FullName, "aspire-apphost"), outside.FullName);
                break;
            case "config":
                File.CreateSymbolicLink(Path.Combine(output.FullName, AspireConfigFile.FileName), outsideFile);
                break;
            case "root-manifest":
                File.CreateSymbolicLink(Path.Combine(output.FullName, "package.json"), outsideFile);
                break;
            case "generated-directory":
                var generatedDirectory = Path.Combine(output.FullName, LanguageInfo.GeneratedFolderName);
                Directory.CreateDirectory(Path.GetDirectoryName(generatedDirectory)!);
                Directory.CreateSymbolicLink(generatedDirectory, outside.FullName);
                break;
            case "generated-file":
                var generated = Directory.CreateDirectory(Path.Combine(output.FullName, LanguageInfo.GeneratedFolderName));
                File.CreateSymbolicLink(Path.Combine(generated.FullName, "sdk.ts"), outsideFile);
                break;
        }
        var service = CreateScaffoldingService(workspace, language, preparationSucceeds: true, dependencyExitCode: 0);

        await Assert.ThrowsAsync<IOException>(() => service.ScaffoldAsync(
            new ScaffoldContext(language, output, SdkVersion: "1.2.3", Channel: "daily") { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        Assert.Equal("{}", await File.ReadAllTextAsync(outsideFile));
        Assert.Equal(["sdk.ts"], outside.EnumerateFileSystemInfos().Select(file => file.Name));
    }

    [Theory]
    [InlineData("yarn", "yarn.lock")]
    [InlineData("pnpm", "pnpm-workspace.yaml")]
    [InlineData("npm", ".modules")]
    public async Task ScaffoldAsync_PreflightsDirectoryTypeConflictsBeforeChangingAppHost(string toolchain, string conflictingPath)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostDirectory = workspace.CreateDirectory("aspire-apphost");
        var appHostPath = Path.Combine(appHostDirectory.FullName, "apphost.mts");
        await File.WriteAllTextAsync(appHostPath, "Original AppHost");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "package.json"), $$"""{"packageManager":"{{toolchain}}@10.0.0"}""");
        if (conflictingPath == ".modules")
        {
            var generatedDirectory = Path.Combine(appHostDirectory.FullName, LanguageInfo.GeneratedFolderName);
            Directory.CreateDirectory(Path.GetDirectoryName(generatedDirectory)!);
            await File.WriteAllTextAsync(generatedDirectory, "Keep this file");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(appHostDirectory.FullName, conflictingPath));
        }
        var service = CreateScaffoldingService(workspace, s_typeScriptLanguage, preparationSucceeds: true, dependencyExitCode: 0);

        await Assert.ThrowsAsync<IOException>(() => service.ScaffoldAsync(
            new ScaffoldContext(s_typeScriptLanguage, workspace.WorkspaceRoot) { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        Assert.Equal("Original AppHost", await File.ReadAllTextAsync(appHostPath));
    }

    [Theory]
    [InlineData("yarn", "yarn.lock")]
    [InlineData("pnpm", "pnpm-workspace.yaml")]
    [SkipOnPlatform(TestPlatforms.Windows, "Unprivileged symbolic link creation is not reliably available on Windows.")]
    public async Task ScaffoldAsync_PreflightsDanglingToolchainLinksBeforeChangingAppHost(string toolchain, string toolchainFile)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostDirectory = workspace.CreateDirectory("aspire-apphost");
        var appHostPath = Path.Combine(appHostDirectory.FullName, "apphost.mts");
        await File.WriteAllTextAsync(appHostPath, "Original AppHost");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "package.json"), $$"""{"packageManager":"{{toolchain}}@10.0.0"}""");
        var externalPath = Path.Combine(workspace.Path, "external.txt");
        File.CreateSymbolicLink(Path.Combine(appHostDirectory.FullName, toolchainFile), externalPath);
        var service = CreateScaffoldingService(workspace, s_typeScriptLanguage, preparationSucceeds: true, dependencyExitCode: 0);

        await Assert.ThrowsAsync<IOException>(() => service.ScaffoldAsync(
            new ScaffoldContext(s_typeScriptLanguage, workspace.WorkspaceRoot) { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        Assert.Equal("Original AppHost", await File.ReadAllTextAsync(appHostPath));
        Assert.False(File.Exists(externalPath));
    }

    [Fact]
    public async Task ScaffoldAsync_ReapplicationPreservesProfilesAndAddsMissingDefaults()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        new AspireConfigFile
        {
            AppHost = new AspireConfigAppHost { Path = "apphost.mts", Language = KnownLanguageId.TypeScript },
            Profiles = new()
            {
                ["https"] = new() { ApplicationUrl = "https://localhost:1234" },
                ["custom"] = new() { EnvironmentVariables = new() { ["EXISTING"] = "value" } }
            }
        }.Save(workspace.Path);
        var service = CreateScaffoldingService(workspace, s_typeScriptLanguage, preparationSucceeds: true, dependencyExitCode: 0,
            scaffoldFiles: new()
            {
                ["apphost.mts"] = "Generated AppHost",
                ["apphost.run.json"] = """{"profiles":{"https":{"applicationUrl":"https://localhost:9999"},"http":{"applicationUrl":"http://localhost:5678"}}}"""
            });

        Assert.True(await service.ScaffoldAsync(
            new ScaffoldContext(s_typeScriptLanguage, workspace.WorkspaceRoot) { OverwriteExistingFiles = true },
            TestContext.Current.CancellationToken));

        await Verify(AspireConfigFile.Load(workspace.Path)!.Profiles);
    }

    [Theory]
    [InlineData("Npm", "npm --prefix")]
    [InlineData("Pnpm", "pnpm --dir")]
    [InlineData("Yarn", "yarn --cwd")]
    [InlineData("Bun", "bun --cwd")]
    [InlineData("Deno", "deno task --cwd")]
    public void RootDelegateScripts_QuoteConfiguredDirectory(string toolchainName, string command)
    {
        var toolchain = Enum.Parse<TypeScriptAppHostToolchain>(toolchainName);
        var scripts = new JsonObject();
        const string directory = "tools/Aspire Host";

        Assert.Empty(ScaffoldingService.AddRootTypeScriptAppHostDelegateScripts(scripts, toolchain, directory));

        var argument = OperatingSystem.IsWindows() ? $"\"{directory}\"" : $"'{directory}'";
        foreach (var script in new[] { "aspire:start", "aspire:build", "aspire:dev" })
        {
            Assert.Equal($"{command} {argument}{(toolchain == TypeScriptAppHostToolchain.Deno ? "" : " run")} {script}", scripts[script]!.GetValue<string>());
        }
    }

    private static ScaffoldingService CreateScaffoldingService(TemporaryWorkspace workspace, LanguageInfo language, bool preparationSucceeds, int dependencyExitCode, Dictionary<string, string>? scaffoldFiles = null)
        => new(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(preparationSucceeds
                        ? new FakeSucceedingAppHostServerProject(path)
                        : new FakeFailingAppHostServerProject(path))
            },
            serverSessionFactory: FakeAppHostServerSessionFactory.CreateForScaffolding(
                scaffoldFiles ?? new Dictionary<string, string> { [language.AppHostFileName!] = "Generated AppHost" },
                new Dictionary<string, string> { ["sdk.ts"] = "Generated SDK" },
                new RuntimeSpec
                {
                    Language = language.LanguageId.Value,
                    DisplayName = language.DisplayName,
                    CodeGenLanguage = language.CodeGenerator,
                    DetectionPatterns = ["apphost.mts"],
                    Execute = new CommandSpec { Command = "node", Args = [] },
                    InstallDependencies = new CommandSpec { Command = "node", Args = [] }
                }),
            languageDiscovery: new TestLanguageDiscovery(language),
            interactionService: new TestInteractionService(),
            environment: new TestEnvironment(),
            logger: NullLogger<ScaffoldingService>.Instance,
            executionContext: workspace.CreateExecutionContext(),
            profilingTelemetry: new ProfilingTelemetry(new ConfigurationBuilder().Build()),
            features: new TestFeatures(),
            processExecutionFactory: new TestProcessExecutionFactory { DefaultExitCode = dependencyExitCode });

    private static readonly LanguageInfo s_typeScriptLanguage = new(
        LanguageId: new LanguageId(KnownLanguageId.TypeScript),
        DisplayName: "TypeScript (Node.js)",
        PackageName: "@aspire/app-host",
        DetectionPatterns: ["apphost.mts", "apphost.ts"],
        CodeGenerator: "TypeScript",
        AppHostFileName: "apphost.mts");

    private static readonly LanguageInfo s_pythonLanguage = new(
        LanguageId: new LanguageId("python"),
        DisplayName: "Python",
        PackageName: "aspire-app-host",
        DetectionPatterns: ["apphost.py"],
        CodeGenerator: "python",
        AppHostFileName: "apphost.py");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetScaffoldDirectory_IsolatesGoAppHost_FromExistingModule(bool hasModule)
    {
        var rootDirectory = Directory.CreateTempSubdirectory();
        var language = DefaultLanguageDiscovery.AllLanguages.Single(language => language.LanguageId.Value == KnownLanguageId.Go);

        try
        {
            if (hasModule)
            {
                File.WriteAllText(Path.Combine(rootDirectory.FullName, "go.mod"), "module existing\n\ngo 1.26\n");
            }

            var scaffoldDirectory = ScaffoldingService.GetScaffoldDirectory(rootDirectory, language);

            Assert.Equal(
                hasModule ? Path.Combine(rootDirectory.FullName, "aspire-apphost") : rootDirectory.FullName,
                scaffoldDirectory.FullName);
            Assert.Equal(
                Path.Combine(scaffoldDirectory.FullName, "apphost.go"),
                ScaffoldingService.GetAppHostPath(rootDirectory, language));
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetScaffoldDirectory_UsesNestedPackage_ForBrownfieldTypeScript()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            File.WriteAllText(Path.Combine(rootDirectory.FullName, "package.json"), "{}");

            var scaffoldDirectory = ScaffoldingService.GetScaffoldDirectory(rootDirectory, s_typeScriptLanguage);

            Assert.Equal(
                Path.Combine(rootDirectory.FullName, ScaffoldingService.BrownfieldTypeScriptAppHostDirectoryName),
                scaffoldDirectory.FullName);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetScaffoldDirectory_UsesRoot_ForGreenfieldTypeScript()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var scaffoldDirectory = ScaffoldingService.GetScaffoldDirectory(rootDirectory, s_typeScriptLanguage);

            Assert.Equal(rootDirectory.FullName, scaffoldDirectory.FullName);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetScaffoldDirectory_UsesRoot_ForNonTypeScript()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            File.WriteAllText(Path.Combine(rootDirectory.FullName, "package.json"), "{}");

            var scaffoldDirectory = ScaffoldingService.GetScaffoldDirectory(rootDirectory, s_pythonLanguage);

            Assert.Equal(rootDirectory.FullName, scaffoldDirectory.FullName);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnsureNestedBrownfieldTypeScriptToolchainFiles_WhenYarnSelected_CreatesLockFile()
    {
        var appHostDirectory = Directory.CreateTempSubdirectory();

        try
        {
            ScaffoldingService.EnsureNestedBrownfieldTypeScriptToolchainFiles(
                appHostDirectory,
                TypeScriptAppHostToolchain.Yarn);

            Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(appHostDirectory.FullName, "yarn.lock")));
        }
        finally
        {
            appHostDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnsureNestedBrownfieldTypeScriptToolchainFiles_WhenYarnLockExists_PreservesContent()
    {
        var appHostDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var yarnLockPath = Path.Combine(appHostDirectory.FullName, "yarn.lock");
            File.WriteAllText(yarnLockPath, "# existing lockfile");

            ScaffoldingService.EnsureNestedBrownfieldTypeScriptToolchainFiles(
                appHostDirectory,
                TypeScriptAppHostToolchain.Yarn);

            Assert.Equal("# existing lockfile", File.ReadAllText(yarnLockPath));
        }
        finally
        {
            appHostDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnsureNestedBrownfieldTypeScriptToolchainFiles_WhenPnpmSelected_CreatesWorkspaceFile()
    {
        var appHostDirectory = Directory.CreateTempSubdirectory();

        try
        {
            ScaffoldingService.EnsureNestedBrownfieldTypeScriptToolchainFiles(
                appHostDirectory,
                TypeScriptAppHostToolchain.Pnpm);

            Assert.Equal(
                """
                packages:
                  - .
                allowBuilds:
                  esbuild: true

                """,
                File.ReadAllText(Path.Combine(appHostDirectory.FullName, "pnpm-workspace.yaml")));
        }
        finally
        {
            appHostDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnsureNestedBrownfieldTypeScriptToolchainFiles_WhenPnpmWorkspaceExists_PreservesContent()
    {
        var appHostDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var pnpmWorkspacePath = Path.Combine(appHostDirectory.FullName, "pnpm-workspace.yaml");
            File.WriteAllText(pnpmWorkspacePath, "allowBuilds:\n  custom-package: true\n");

            ScaffoldingService.EnsureNestedBrownfieldTypeScriptToolchainFiles(
                appHostDirectory,
                TypeScriptAppHostToolchain.Pnpm);

            Assert.Equal("allowBuilds:\n  custom-package: true\n", File.ReadAllText(pnpmWorkspacePath));
        }
        finally
        {
            appHostDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SerializePackageJson_PreservesTrailingNewLine_WhenOriginalHadOne()
    {
        var packageJson = JsonNode.Parse("""{ "scripts": { "aspire:start": "npm --prefix aspire-apphost run aspire:start" } }""")!.AsObject();

        var serialized = ScaffoldingService.SerializePackageJson(packageJson, "{\n}\n");

        Assert.EndsWith("\n", serialized);
    }

    [Fact]
    public void SerializePackageJson_PreservesTrailingNewLineStyle_WhenOriginalHadWindowsNewLine()
    {
        var packageJson = JsonNode.Parse("""{ "scripts": { "aspire:start": "npm --prefix aspire-apphost run aspire:start" } }""")!.AsObject();

        var serialized = ScaffoldingService.SerializePackageJson(packageJson, "{\r\n}\r\n");

        Assert.EndsWith("\r\n", serialized);
    }

    [Fact]
    public void SerializePackageJson_DoesNotAddTrailingNewLine_WhenOriginalDidNotHaveOne()
    {
        var packageJson = JsonNode.Parse("""{ "scripts": { "aspire:start": "npm --prefix aspire-apphost run aspire:start" } }""")!.AsObject();

        var serialized = ScaffoldingService.SerializePackageJson(packageJson, "{}");

        Assert.False(serialized.EndsWith(Environment.NewLine, StringComparison.Ordinal));
    }

    [Fact]
    public void AddRootTypeScriptAppHostDelegateScripts_AddsMissingScriptsWithSelectedToolchain()
    {
        var scripts = JsonNode.Parse("""{ "test": "vitest" }""")!.AsObject();

        var preservedScriptNames = ScaffoldingService.AddRootTypeScriptAppHostDelegateScripts(
            scripts,
            TypeScriptAppHostToolchain.Pnpm,
            "apps/web/aspire-apphost");

        Assert.Empty(preservedScriptNames);
        Assert.Equal("vitest", scripts["test"]?.GetValue<string>());
        Assert.Equal("pnpm --dir apps/web/aspire-apphost run aspire:start", scripts["aspire:start"]?.GetValue<string>());
        Assert.Equal("pnpm --dir apps/web/aspire-apphost run aspire:build", scripts["aspire:build"]?.GetValue<string>());
        Assert.Equal("pnpm --dir apps/web/aspire-apphost run aspire:dev", scripts["aspire:dev"]?.GetValue<string>());
    }

    [Fact]
    public void AddRootTypeScriptAppHostDelegateScripts_UsesDenoTasks()
    {
        var scripts = new JsonObject();

        var preservedScriptNames = ScaffoldingService.AddRootTypeScriptAppHostDelegateScripts(
            scripts,
            TypeScriptAppHostToolchain.Deno,
            "apps/web/aspire-apphost");

        Assert.Empty(preservedScriptNames);
        Assert.Equal("deno task --cwd apps/web/aspire-apphost aspire:start", scripts["aspire:start"]?.GetValue<string>());
        Assert.Equal("deno task --cwd apps/web/aspire-apphost aspire:build", scripts["aspire:build"]?.GetValue<string>());
        Assert.Equal("deno task --cwd apps/web/aspire-apphost aspire:dev", scripts["aspire:dev"]?.GetValue<string>());
    }

    [Fact]
    public void AddRootTypeScriptAppHostDelegateScripts_UsesAppHostToolchain()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var appHostDirectory = Directory.CreateDirectory(Path.Combine(rootDirectory.FullName, ScaffoldingService.BrownfieldTypeScriptAppHostDirectoryName));
            File.WriteAllText(Path.Combine(rootDirectory.FullName, "package.json"), "{ \"packageManager\": \"npm@10.0.0\" }");
            File.WriteAllText(Path.Combine(appHostDirectory.FullName, "package.json"), "{ \"packageManager\": \"pnpm@10.0.0\" }");
            var scripts = new JsonObject();

            var preservedScriptNames = ScaffoldingService.AddRootTypeScriptAppHostDelegateScripts(
                scripts,
                appHostDirectory,
                ScaffoldingService.BrownfieldTypeScriptAppHostDirectoryName,
                new TestEnvironment(),
                logger: null);

            Assert.Empty(preservedScriptNames);
            Assert.Equal("pnpm --dir aspire-apphost run aspire:start", scripts["aspire:start"]?.GetValue<string>());
            Assert.Equal("pnpm --dir aspire-apphost run aspire:build", scripts["aspire:build"]?.GetValue<string>());
            Assert.Equal("pnpm --dir aspire-apphost run aspire:dev", scripts["aspire:dev"]?.GetValue<string>());
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AddRootTypeScriptAppHostDelegateScripts_PreservesExistingAspireScripts()
    {
        var scripts = JsonNode.Parse("""
            {
              "aspire:start": "custom-start",
              "aspire:build": "npm --prefix aspire-apphost run aspire:build"
            }
            """)!.AsObject();

        var preservedScriptNames = ScaffoldingService.AddRootTypeScriptAppHostDelegateScripts(
            scripts,
            TypeScriptAppHostToolchain.Npm,
            "aspire-apphost");

        Assert.Equal(["aspire:start"], preservedScriptNames);
        Assert.Equal("custom-start", scripts["aspire:start"]?.GetValue<string>());
        Assert.Equal("npm --prefix aspire-apphost run aspire:build", scripts["aspire:build"]?.GetValue<string>());
        Assert.Equal("npm --prefix aspire-apphost run aspire:dev", scripts["aspire:dev"]?.GetValue<string>());
    }

    [Fact]
    public void GetScaffoldedAppHostRelativePath_UsesActualScaffoldedFile_WhenDefaultFileNameDiffers()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var relativePath = ScaffoldingService.GetScaffoldedAppHostRelativePath(
                rootDirectory,
                rootDirectory,
                s_typeScriptLanguage,
                ["apphost.ts"]);

            Assert.Equal("apphost.ts", relativePath);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetScaffoldedAppHostRelativePath_UsesNestedActualScaffoldedFile_ForBrownfieldTypeScript()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            var scaffoldDirectory = Directory.CreateDirectory(Path.Combine(rootDirectory.FullName, ScaffoldingService.BrownfieldTypeScriptAppHostDirectoryName));

            var relativePath = ScaffoldingService.GetScaffoldedAppHostRelativePath(
                rootDirectory,
                scaffoldDirectory,
                s_typeScriptLanguage,
                ["apphost.ts"]);

            Assert.Equal("aspire-apphost/apphost.ts", relativePath);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetConflictingScaffoldFiles_IgnoresMergeableFilesButReturnsOtherExistingFiles()
    {
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            File.WriteAllText(Path.Combine(rootDirectory.FullName, ".gitignore"), "node_modules/\n");
            File.WriteAllText(Path.Combine(rootDirectory.FullName, "package.json"), "{}");
            File.WriteAllText(Path.Combine(rootDirectory.FullName, "apphost.mts"), string.Empty);

            var conflicts = ScaffoldingService.GetConflictingScaffoldFiles(
                rootDirectory.FullName,
                [".gitignore", "package.json", "apphost.mts"]);

            Assert.Equal(["apphost.mts"], conflicts);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void MergeGitIgnoreContent_AppendsMissingEntriesWithoutOverwritingExistingContent()
    {
        var existingContent = "node_modules/\ncustom/\n";
        var scaffoldContent = "node_modules/\ndist/\n.aspire/\n";

        var mergedContent = ScaffoldingService.MergeGitIgnoreContent(existingContent, scaffoldContent);
        var lines = mergedContent.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.Equal(
            ["node_modules/", "custom/", "dist/", ".aspire/"],
            lines);
    }

    [Fact]
    public void GetConflictingScaffoldFiles_TreatsVsCodeSettingsAsMergeable()
    {
        // Almost every existing repository opened in VS Code already has a .vscode/settings.json,
        // and the Java scaffold writes one. Reporting it as a conflict aborts init entirely.
        var rootDirectory = Directory.CreateTempSubdirectory();

        try
        {
            Directory.CreateDirectory(Path.Combine(rootDirectory.FullName, ".vscode"));
            File.WriteAllText(Path.Combine(rootDirectory.FullName, ".vscode", "settings.json"), "{}");

            var conflicts = ScaffoldingService.GetConflictingScaffoldFiles(
                rootDirectory.FullName,
                [".vscode/settings.json"]);

            Assert.Empty(conflicts);
        }
        finally
        {
            rootDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void MergeVsCodeSettingsContent_AddsMissingSettingsAndKeepsTheDeveloperValues()
    {
        var existingContent = """
            {
              "editor.formatOnSave": true,
              "java.compile.nullAnalysis.mode": "automatic"
            }
            """;
        var scaffoldContent = """
            {
              "java.project.sourcePaths": [".", ".aspire/modules"],
              "java.compile.nullAnalysis.mode": "disabled"
            }
            """;

        var merged = JsonNode.Parse(
            ScaffoldingService.MergeVsCodeSettingsContent(existingContent, scaffoldContent))!.AsObject();

        Assert.True(merged["editor.formatOnSave"]!.GetValue<bool>());
        // A setting the developer chose is theirs, so the scaffold does not overwrite it.
        Assert.Equal("automatic", merged["java.compile.nullAnalysis.mode"]!.GetValue<string>());
        Assert.Equal([".", ".aspire/modules"], merged["java.project.sourcePaths"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    [Fact]
    public void MergeVsCodeSettingsContent_UnionsSourcePathsWithoutDroppingExistingEntries()
    {
        var existingContent = """
            {
              "java.project.sourcePaths": ["src/main/java", "."]
            }
            """;
        var scaffoldContent = """
            {
              "java.project.sourcePaths": [".", ".aspire/modules"]
            }
            """;

        var merged = JsonNode.Parse(
            ScaffoldingService.MergeVsCodeSettingsContent(existingContent, scaffoldContent))!.AsObject();

        Assert.Equal(
            ["src/main/java", ".", ".aspire/modules"],
            merged["java.project.sourcePaths"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    [Fact]
    public void MergeVsCodeSettingsContent_ReadsSettingsThatUseCommentsAndTrailingCommas()
    {
        // VS Code settings are JSONC, and its own UI writes the "// Place your settings" header.
        var existingContent = """
            {
              // Place your settings in this file.
              "editor.tabSize": 4,
            }
            """;
        var scaffoldContent = """
            {
              "java.project.sourcePaths": ["."]
            }
            """;

        var merged = JsonNode.Parse(
            ScaffoldingService.MergeVsCodeSettingsContent(existingContent, scaffoldContent))!.AsObject();

        Assert.Equal(4, merged["editor.tabSize"]!.GetValue<int>());
        Assert.Equal(["."], merged["java.project.sourcePaths"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    [Fact]
    public void MergeVsCodeSettingsContent_PreservesSettingsThatCannotBeParsed()
    {
        // A settings.json broken mid-edit, or one using a JSONC construct the parser does not accept.
        // Overwriting it discards editor configuration the developer may have accumulated for years,
        // and `aspire init` gives no warning that it happened.
        var existingContent = """
            {
              "editor.formatOnSave": true,
              "java.project.sourcePaths": ["src/main/java"
            }
            """;
        var scaffoldContent = """
            {
              "java.project.sourcePaths": [".", ".aspire/modules"]
            }
            """;

        var merged = ScaffoldingService.MergeVsCodeSettingsContent(existingContent, scaffoldContent);

        Assert.Equal(existingContent, merged);
    }

    [Fact]
    public void MergeVsCodeSettingsContent_LeavesTheFileAloneWhenEverySettingIsAlreadyPresent()
    {
        // Nothing to add means nothing is rewritten, so comments and formatting survive re-running init.
        var existingContent = """
            {
              // keep me
              "java.project.sourcePaths": [".", ".aspire/modules"]
            }
            """;
        var scaffoldContent = """
            {
              "java.project.sourcePaths": [".", ".aspire/modules"]
            }
            """;

        Assert.Equal(existingContent, ScaffoldingService.MergeVsCodeSettingsContent(existingContent, scaffoldContent));
    }

    [Fact]
    public void MergeVsCodeSettingsContent_KeepsTheExistingFileWhenItIsNotUsableJson()
    {
        // Preferring the scaffold here would silently discard the developer's whole settings file.
        var merged = ScaffoldingService.MergeVsCodeSettingsContent("not json at all", """{"a": 1}""");

        Assert.Equal("not json at all", merged);
    }

    [Fact]
    public void MergeGitIgnoreContent_DoesNotAddDuplicateAspireEntryWhenEquivalentEntryAlreadyExists()
    {
        var existingContent = "/.aspire/\n";
        var scaffoldContent = ".aspire/\n";

        var mergedContent = ScaffoldingService.MergeGitIgnoreContent(existingContent, scaffoldContent);

        Assert.Equal(existingContent, mergedContent);
    }
}
