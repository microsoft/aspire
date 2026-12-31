// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.EndToEnd.Tests.Helpers;
using Aspire.Cli.Resources;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for restoring and code-generating .NET hosting integration project references
/// from polyglot AppHosts.
/// </summary>
public sealed class ProjectReferenceTests(ITestOutputHelper output)
{
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task AddFromCustomSourceRestoresProjectReferenceClosure()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        if (strategy.Mode is not (CliInstallMode.LocalHive or CliInstallMode.LocalArchive or CliInstallMode.PullRequest))
        {
            Assert.Skip("This test requires a CLI archive containing the matching Aspire integration packages.");
        }

        var workspace = TemporaryWorkspace.Create(output);
        // The probe package is referenced only by MyIntegration and exists only in the invocation's
        // custom source. Its successful extraction proves the generated restore processed the project closure.
        CreateRestoreProbePackage(Path.Combine(workspace.WorkspaceRoot.FullName, "source-feed"));
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "empty-source"));

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(
            repoRoot,
            strategy,
            output,
            workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(
            terminal,
            workspace,
            auto,
            counter,
            output,
            TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        await auto.RunCommandAsync("export NUGET_PACKAGES=\"$PWD/.nuget-packages\"", counter);
        await auto.RunCommandAsync(
            "CLI_VERSION=$(aspire --version) && " +
            "PACKAGE_DIR=$(find \"$HOME/.aspire/hives\" -path \"*/packages/Aspire.Hosting.$CLI_VERSION.nupkg\" -printf '%h\\n' -quit) && " +
            "test -n \"$PACKAGE_DIR\" && mkdir -p source-feed && cp \"$PACKAGE_DIR\"/*.nupkg source-feed/",
            counter);

        await auto.TypeAsync("aspire init --language typescript --non-interactive --suppress-agent-init");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Created apphost.mts", timeout: TimeSpan.FromMinutes(2));
        await auto.WaitForSuccessPromptAsync(counter);

        // Establish a package-only restore before introducing the project integration. The second
        // add below must transition this existing AppHost to a mixed package/project graph rather
        // than only proving that a graph created as mixed from the outset can restore.
        await auto.TypeAsync("aspire add Aspire.Hosting.Redis --source source-feed --non-interactive");
        await auto.EnterAsync();
        await auto.WaitForAspireAddSuccessAsync(counter, TimeSpan.FromMinutes(3));
        await auto.RunCommandAsync("grep -q addRedis .aspire/modules/aspire.mts", counter);

        var workDir = workspace.WorkspaceRoot.FullName;
        var configPath = Path.Combine(workDir, "aspire.config.json");
        var config = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject()
            ?? throw new InvalidOperationException("Expected aspire.config.json to contain a JSON object.");
        var packages = config["packages"] as JsonObject ?? new JsonObject();
        packages["MyIntegration"] = "./MyIntegration/MyIntegration.csproj";
        config["packages"] = packages;
        File.WriteAllText(configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var integrationDirectory = Directory.CreateDirectory(Path.Combine(workDir, "MyIntegration"));
        // The project deliberately clears ambient sources. Its project file uses the CLI-provided
        // source and alias hints to construct an invocation-scoped mapped feed.
        File.WriteAllText(Path.Combine(integrationDirectory.FullName, "NuGet.Config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="empty" value="../empty-source" />
              </packageSources>
            </configuration>
            """);
        File.WriteAllText(Path.Combine(integrationDirectory.FullName, "MyIntegration.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <_AspireIntegrationNuGetConfig>$([System.IO.Path]::GetFullPath('$(MSBuildProjectDirectory)/$(BaseIntermediateOutputPath)AspireIntegration.NuGet.Config'))</_AspireIntegrationNuGetConfig>
                <!--
                  NuGet computes the project's source locations before the config below is applied,
                  so the source still has to be added here. The injected config supplies the alias
                  mapping that makes this source eligible under the ambient mapping policy.
                -->
                <RestoreAdditionalProjectSources>$(RestoreAdditionalProjectSources);$(AspireIntegrationPackageSources)</RestoreAdditionalProjectSources>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Aspire.Hosting" Version="$(AspireIntegrationHostingVersion)" />
                <PackageReference Include="Custom.RestoreProbe" Version="1.0.0" />
              </ItemGroup>
              <!--
                This is an intentionally unsupported NuGet escape hatch. It demonstrates that a
                sufficiently motivated project can add a mapped feed without replacing its normally
                discovered configuration.
              -->
              <Target Name="WriteAspireIntegrationNuGetConfig"
                      BeforeTargets="_GenerateRestoreProjectSpec">
                <Error Condition="'$(AspireIntegrationPackageSources)' == ''"
                       Text="AspireIntegrationPackageSources was not provided." />
                <Error Condition="'$(AspireIntegrationPackageSourceAlias)' == ''"
                       Text="AspireIntegrationPackageSourceAlias was not provided." />
                <PropertyGroup>
                  <_AspireIntegrationPackageSource>$([System.String]::Copy('$(AspireIntegrationPackageSources)').Split(';').GetValue(0))</_AspireIntegrationPackageSource>
                  <_AspireIntegrationNuGetConfigContent><![CDATA[
            <configuration>
              <packageSources>
                <add key="$(AspireIntegrationPackageSourceAlias)" value="$(_AspireIntegrationPackageSource)" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="$(AspireIntegrationPackageSourceAlias)">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
                  ]]></_AspireIntegrationNuGetConfigContent>
                </PropertyGroup>
                <MakeDir Directories="$([System.IO.Path]::GetDirectoryName('$(_AspireIntegrationNuGetConfig)'))" />
                <WriteLinesToFile File="$(_AspireIntegrationNuGetConfig)"
                                  Lines="$(_AspireIntegrationNuGetConfigContent)"
                                  Overwrite="true" />
              </Target>
              <Target Name="ApplyAspireIntegrationNuGetConfig"
                      AfterTargets="_GenerateRestoreProjectSpec"
                      DependsOnTargets="WriteAspireIntegrationNuGetConfig">
                <ItemGroup>
                  <_RestoreGraphEntry Update="@(_RestoreGraphEntry)"
                                      Condition="'%(_RestoreGraphEntry.Type)' == 'ProjectSpec' and
                                                 '%(_RestoreGraphEntry.ProjectUniqueName)' == '$(MSBuildProjectFullPath)'">
                    <ConfigFilePaths>$(_AspireIntegrationNuGetConfig);%(_RestoreGraphEntry.ConfigFilePaths)</ConfigFilePaths>
                  </_RestoreGraphEntry>
                </ItemGroup>
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(integrationDirectory.FullName, "MyIntegrationExtensions.cs"), """
            using Aspire.Hosting;
            using Aspire.Hosting.ApplicationModel;

            namespace Aspire.Hosting;

            public static class MyIntegrationExtensions
            {
                [AspireExport]
                public static IResourceBuilder<ContainerResource> AddMyService(
                    this IDistributedApplicationBuilder builder, string name)
                    => builder.AddContainer(name, "redis", "latest");
            }
            """);

        // The project deliberately excludes ambient feeds, so preserve the already resolved
        // third-party closure as an offline source before clearing the cache. The mixed-graph
        // operation must then restore every package and project from sources rather than reusing the
        // package-only assets above. A new CLI process performs the second add.
        await auto.RunCommandAsync(
            "find \"$NUGET_PACKAGES\" -name '*.nupkg' -exec cp {} source-feed/ \\; && " +
            "rm -rf \"$NUGET_PACKAGES\" && mkdir -p \"$NUGET_PACKAGES\"",
            counter);

        await auto.TypeAsync("aspire add Aspire.Hosting.PostgreSQL --source source-feed --non-interactive");
        await auto.EnterAsync();
        await auto.WaitForAspireAddSuccessAsync(counter, TimeSpan.FromMinutes(3));

        await auto.RunCommandAsync(
            "test -f .nuget-packages/custom.restoreprobe/1.0.0/.nupkg.metadata && " +
            "test -f MyIntegration/obj/AspireIntegration.NuGet.Config && " +
            "grep -q 'packageSource key=\"aspire-apphost-' MyIntegration/obj/AspireIntegration.NuGet.Config && " +
            "grep -q addMyService .aspire/modules/aspire.mts && " +
            "grep -q addRedis .aspire/modules/aspire.mts && " +
            "grep -q addPostgres .aspire/modules/aspire.mts",
            counter);
    }

    private static void CreateRestoreProbePackage(string sourceDirectory)
    {
        Directory.CreateDirectory(sourceDirectory);
        var packagePath = Path.Combine(sourceDirectory, "Custom.RestoreProbe.1.0.0.nupkg");
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        var nuspec = archive.CreateEntry("Custom.RestoreProbe.nuspec");
        using (var writer = new StreamWriter(nuspec.Open()))
        {
            writer.Write("""
                <?xml version="1.0"?>
                <package>
                  <metadata>
                    <id>Custom.RestoreProbe</id>
                    <version>1.0.0</version>
                    <authors>Aspire</authors>
                    <description>Verifies project-reference restore source hints.</description>
                  </metadata>
                </package>
                """);
        }

        archive.CreateEntry("lib/net10.0/_._");
    }

    [Fact]
    public async Task TypeScriptAppHostWithProjectReferenceIntegration()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var isLinuxReproduction = Environment.GetEnvironmentVariable("REPRODUCE_RUNNER_OS") == "ubuntu-latest" &&
            Environment.GetEnvironmentVariable("TEST_FILTER") == $"--filter-method \"*.{nameof(TypeScriptAppHostWithProjectReferenceIntegration)}\"";
        var strategy = isLinuxReproduction
            ? CliInstallStrategy.FromLocalHive(Path.Combine(AppContext.BaseDirectory, "project-reference-repro-cli.tar.gz"))
            : CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace, enableDcpDiagnostics: isLinuxReproduction);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Step 1: Create a TypeScript AppHost (so we get the SDK version in aspire.config.json)
        await auto.TypeAsync("aspire init --language typescript --non-interactive");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Created apphost.mts", timeout: TimeSpan.FromMinutes(2));
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 2: Create the integration project, update aspire.config.json, and modify apphost.mts
        {
            var workDir = workspace.WorkspaceRoot.FullName;

            // Read the SDK version from the aspire.config.json that aspire init created.
            var configPath = Path.Combine(workDir, "aspire.config.json");
            var configJson = File.ReadAllText(configPath);
            using var doc = JsonDocument.Parse(configJson);
            var sdkVersion = doc.RootElement.GetProperty("sdk").GetProperty("version").GetString()!;

            // Create the .NET hosting integration project
            var integrationDir = Path.Combine(workDir, "MyIntegration");
            Directory.CreateDirectory(integrationDir);

            File.WriteAllText(Path.Combine(integrationDir, "MyIntegration.csproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Aspire.Hosting" Version="{{sdkVersion}}" />
                  </ItemGroup>
                </Project>
                """);

            // Write a nuget.config in the workspace root so MyIntegration.csproj can resolve
            // Aspire.Hosting from the configured channel's package source (hive or feed).
            // Without this, NuGet walks up from MyIntegration/ and finds no config pointing
            // to the hive, falling back to nuget.org which doesn't have prerelease versions.
            var aspireHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspire");
            var hivesDir = Path.Combine(aspireHome, "hives");
            if (Directory.Exists(hivesDir))
            {
                var hiveDirs = Directory.GetDirectories(hivesDir);
                var sourceLines = new List<string> { """<add key="nuget.org" value="https://api.nuget.org/v3/index.json" />""" };
                foreach (var hiveDir in hiveDirs)
                {
                    var packagesDir = Path.Combine(hiveDir, "packages");
                    if (Directory.Exists(packagesDir))
                    {
                        var hiveName = Path.GetFileName(hiveDir);
                        sourceLines.Insert(0, $"""<add key="hive-{hiveName}" value="{packagesDir}" />""");
                    }
                }
                var nugetConfig = $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <configuration>
                      <packageSources>
                        <clear />
                        {string.Join("\n        ", sourceLines)}
                      </packageSources>
                    </configuration>
                    """;
                File.WriteAllText(Path.Combine(workDir, "nuget.config"), nugetConfig);
            }

            File.WriteAllText(Path.Combine(integrationDir, "MyIntegrationExtensions.cs"), """
                using Aspire.Hosting;
                using Aspire.Hosting.ApplicationModel;

                namespace Aspire.Hosting;

                public static class MyIntegrationExtensions
                {
                    [AspireExport]
                    public static IResourceBuilder<ContainerResource> AddMyService(
                        this IDistributedApplicationBuilder builder, string name)
                        => builder.AddContainer(name, "redis", "latest");
                }
                """);

            // Update aspire.config.json to add the project reference.
            var config = JsonNode.Parse(configJson)?.AsObject()
                ?? throw new InvalidOperationException("Expected aspire.config.json to contain a JSON object.");
            var packages = config["packages"] as JsonObject ?? new JsonObject();
            packages["MyIntegration"] = "./MyIntegration/MyIntegration.csproj";
            config["packages"] = packages;

            var updatedJson = config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, updatedJson);

            // Delete the generated .aspire/modules folder to force re-codegen with the new integration
            var modulesDir = Path.Combine(workDir, ".aspire", "modules");
            if (Directory.Exists(modulesDir))
            {
                Directory.Delete(modulesDir, recursive: true);
            }

            // Update apphost.mts to use the custom integration
            File.WriteAllText(Path.Combine(workDir, "apphost.mts"), """
                import { createBuilder } from './.aspire/modules/aspire.mjs';

                const builder = await createBuilder();
                await builder.addMyService("my-svc");
                await builder.build().run();
                """);
        }

        // Step 3: Start the AppHost (triggers project ref build + codegen)
        await auto.TypeAsync("aspire start --non-interactive 2>&1 | tee /tmp/aspire-start-output.txt");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(s =>
        {
            if (s.ContainsText(RunCommandStrings.AppHostFailedToBuild))
            {
                // Dump child logs before failing
                return true;
            }
            return s.ContainsText(RunCommandStrings.AppHostStartedSuccessfully);
        }, timeout: TimeSpan.FromMinutes(2), description: "waiting for apphost start success or failure");
        await auto.WaitForSuccessPromptAsync(counter);

        // If start failed, dump the child log for debugging before the test fails
        await auto.TypeAsync("CHILD_LOG=$(ls -t ~/.aspire/logs/cli_*detach*.log 2>/dev/null | head -1) && if [ -n \"$CHILD_LOG\" ]; then echo '=== CHILD LOG ==='; cat \"$CHILD_LOG\"; echo '=== END CHILD LOG ==='; fi");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(10));

        // Step 4: Verify the custom integration was code-generated
        await auto.TypeAsync("grep addMyService .aspire/modules/aspire.mts");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("addMyService", timeout: TimeSpan.FromSeconds(5));
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 5: Wait for the custom resource to be up
        var diagnosticsDirectory = CliE2EAutomatorHelpers.DiagnosticsDirectoryName;
        // Collect the resource state before teardown without replacing the original exit status.
        await auto.TypeAsync($"""
            aspire wait my-svc --timeout 60; status=$?; if [ "$status" -ne 0 ]; then mkdir -p "{diagnosticsDirectory}"; timeout 5s aspire describe my-svc --format json > "{diagnosticsDirectory}/my-svc-describe.json" 2>&1; timeout 5s aspire logs my-svc --format json > "{diagnosticsDirectory}/my-svc-logs.json" 2>&1; fi; (exit "$status")
            """);
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(90));

        // Step 6: Verify the resource appears in describe
        await auto.TypeAsync("aspire describe my-svc --format json > /tmp/my-svc-describe.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(15));
        await auto.TypeAsync("cat /tmp/my-svc-describe.json");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("my-svc", timeout: TimeSpan.FromSeconds(5));
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 7: Clean up
        await auto.TypeAsync("aspire stop");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);
    }
}
