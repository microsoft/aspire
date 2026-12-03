// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for Central Package Management (CPM) compatibility.
/// Validates that aspire update correctly handles CPM projects.
/// Each test class runs as a separate CI job for parallelization.
/// </summary>
public sealed class CentralPackageManagementTests(ITestOutputHelper output)
{
    [Fact]
    public async Task AspireUpdateMigratesAppHostSdkToCentrallyManagedPackage()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Disable update notifications to prevent the CLI self-update prompt
        // from appearing after "Update successful!" and blocking the test.
        await auto.TypeAsync("aspire config set features.updateNotificationsEnabled false -g");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Set up an old-format AppHost project with CPM that has a PackageVersion
        // for Aspire.Hosting.AppHost. Starting with 17, the Aspire.Hosting.AppHost
        // package replaces the obsolete Aspire.AppHost.Sdk, so the update migrates the
        // project to Microsoft.NET.Sdk and keeps the PackageVersion as the central version.
        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "CpmTest");
        var appHostDir = Path.Combine(projectDir, "CpmTest.AppHost");
        var appHostCsprojPath = Path.Combine(appHostDir, "CpmTest.AppHost.csproj");
        var directoryPackagesPropsPath = Path.Combine(projectDir, "Directory.Packages.props");
        var containerAppHostCsprojPath = CliE2ETestHelpers.ToContainerPath(appHostCsprojPath, workspace);

        Directory.CreateDirectory(appHostDir);

        File.WriteAllText(appHostCsprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
                <Sdk Name="Aspire.AppHost.Sdk" Version="9.1.0" />
                <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsAspireHost>true</IsAspireHost>
                </PropertyGroup>
                <ItemGroup>
                    <PackageReference Include="Aspire.Hosting.AppHost" />
                </ItemGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(appHostDir, "Program.cs"), """
            var builder = DistributedApplication.CreateBuilder(args);
            builder.Build().Run();
            """);

        File.WriteAllText(directoryPackagesPropsPath, """
            <Project>
                <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                </PropertyGroup>
                <ItemGroup>
                    <PackageVersion Include="Aspire.Hosting.AppHost" Version="9.1.0" />
                </ItemGroup>
            </Project>
            """);

        // Use --channel stable to skip the channel selection prompt that appears
        // in CI when PR hive directories are present.
        await auto.TypeAsync($"aspire update --project \"{containerAppHostCsprojPath}\" --channel stable");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Perform updates?", timeout: TimeSpan.FromSeconds(60));
        await auto.EnterAsync(); // confirm "Perform updates?" (default: Yes)
        // Stable channel does not prompt for NuGet.config creation because it maps
        // Aspire* to nuget.org and there is no existing config.
        await auto.WaitUntilTextAsync("Update successful!", timeout: TimeSpan.FromSeconds(60));
        await auto.WaitForSuccessPromptAsync(counter);

        var migratedVersion = AssertMigratedToCentrallyManagedAppHostPackage(appHostCsprojPath, directoryPackagesPropsPath);
        Assert.NotEqual("9.1.0", migratedVersion);

        await auto.TypeAsync($"dotnet restore \"{containerAppHostCsprojPath}\"");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(120));
        // Clean up: re-enable update notifications
        await auto.TypeAsync("aspire config delete features.updateNotificationsEnabled -g");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);
    }

    [Fact]
    public async Task AspireUpdateIsNoOpAfterAppHostSdkMigrationWithCentralPackageManagement()
    {
        // After the obsolete Aspire.AppHost.Sdk is migrated to a centrally managed
        // Aspire.Hosting.AppHost package, a second `aspire update` must treat the
        // project as current rather than migrating or rewriting the central version again.
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Disable update notifications to prevent the CLI self-update prompt
        // from appearing after "Update successful!" and blocking the test.
        await auto.TypeAsync("aspire config set features.updateNotificationsEnabled false -g");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "CpmTest");
        var appHostDir = Path.Combine(projectDir, "CpmTest.AppHost");
        var appHostCsprojPath = Path.Combine(appHostDir, "CpmTest.AppHost.csproj");
        var directoryPackagesPropsPath = Path.Combine(projectDir, "Directory.Packages.props");
        var containerAppHostCsprojPath = CliE2ETestHelpers.ToContainerPath(appHostCsprojPath, workspace);

        Directory.CreateDirectory(appHostDir);

        File.WriteAllText(appHostCsprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
                <Sdk Name="Aspire.AppHost.Sdk" Version="9.1.0" />
                <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsAspireHost>true</IsAspireHost>
                </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(appHostDir, "Program.cs"), """
            var builder = DistributedApplication.CreateBuilder(args);
            builder.Build().Run();
            """);

        // Start with a CPM-enabled props file that has no AppHost package version yet.
        File.WriteAllText(directoryPackagesPropsPath, """
            <Project>
                <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                </PropertyGroup>
            </Project>
            """);

        // Stable channel does not prompt for NuGet.config creation because it maps
        // Aspire* to nuget.org and there is no existing config.
        await auto.TypeAsync($"aspire update --project \"{containerAppHostCsprojPath}\" --channel stable");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Perform updates?", timeout: TimeSpan.FromSeconds(60));
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Update successful!", timeout: TimeSpan.FromSeconds(60));
        await auto.WaitForSuccessPromptAsync(counter);

        AssertMigratedToCentrallyManagedAppHostPackage(appHostCsprojPath, directoryPackagesPropsPath);
        var migratedCsproj = File.ReadAllText(appHostCsprojPath);
        var migratedProps = File.ReadAllText(directoryPackagesPropsPath);

        await auto.TypeAsync($"aspire update --project \"{containerAppHostCsprojPath}\" --channel stable");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Project is up to date!", timeout: TimeSpan.FromSeconds(60));
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(120));

        Assert.Equal(migratedCsproj, File.ReadAllText(appHostCsprojPath));
        Assert.Equal(migratedProps, File.ReadAllText(directoryPackagesPropsPath));

        await auto.TypeAsync($"dotnet restore \"{containerAppHostCsprojPath}\"");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(120));

        await auto.TypeAsync("aspire config delete features.updateNotificationsEnabled -g");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);
    }

    private static string AssertMigratedToCentrallyManagedAppHostPackage(string appHostCsprojPath, string directoryPackagesPropsPath)
    {
        var appHostProject = XDocument.Load(appHostCsprojPath);
        Assert.Equal("Microsoft.NET.Sdk", appHostProject.Root?.Attribute("Sdk")?.Value);
        Assert.DoesNotContain(appHostProject.Descendants(), element => element.Name.LocalName == "Sdk");
        var packageReference = Assert.Single(appHostProject.Descendants(),
            element => element.Name.LocalName == "PackageReference"
                && element.Attribute("Include")?.Value == "Aspire.Hosting.AppHost");
        Assert.Null(packageReference.Attribute("Version"));

        var packageVersion = Assert.Single(XDocument.Load(directoryPackagesPropsPath).Descendants(),
            element => element.Name.LocalName == "PackageVersion"
                && element.Attribute("Include")?.Value == "Aspire.Hosting.AppHost");
        var version = packageVersion.Attribute("Version")?.Value;
        Assert.NotNull(version);
        Assert.NotEmpty(version);
        return version;
    }

    [Fact]
    public async Task AspireAddPackageVersionToDirectoryPackagesProps()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Set up an AppHost project with CPM, but no installed packages
        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "CpmTest");
        var appHostDir = Path.Combine(projectDir, "CpmTest.AppHost");
        var appHostCsprojPath = Path.Combine(appHostDir, "CpmTest.AppHost.csproj");
        var directoryPackagesPropsPath = Path.Combine(projectDir, "Directory.Packages.props");
        var containerAppHostCsprojPath = CliE2ETestHelpers.ToContainerPath(appHostCsprojPath, workspace);

        Directory.CreateDirectory(appHostDir);

        File.WriteAllText(appHostCsprojPath, """
            <Project Sdk="Aspire.AppHost.Sdk/13.1.2">
                <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsAspireHost>true</IsAspireHost>
                </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(appHostDir, "Program.cs"), """
            var builder = DistributedApplication.CreateBuilder(args);
            builder.Build().Run();
            """);

        File.WriteAllText(directoryPackagesPropsPath, """
            <Project>
                <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                </PropertyGroup>
            </Project>
            """);

        await auto.TypeAsync("aspire add Aspire.Hosting.Redis --non-interactive");
        await auto.EnterAsync();

        await auto.WaitForSuccessPromptAsync(counter);

        // Verify the AppHost project does not end up with a version-pinned Redis PackageReference.
        {
            var appHostProject = XDocument.Load(appHostCsprojPath);
            var directoryPackagesProps = XDocument.Load(directoryPackagesPropsPath);

            static IEnumerable<XElement> FindRedisProperties(XDocument document, string propertyName)
            {
                return document.Descendants()
                    .Where(element => element.Name.LocalName == propertyName)
                    .Where(element => string.Equals((string?)element.Attribute("Include"), "Aspire.Hosting.Redis", StringComparison.Ordinal));
            }

            var projectHasRedisVersionPin = FindRedisProperties(appHostProject, "PackageReference")
                .Any(element => element.Attribute("Version") is not null);
            var directoryPackagesHasRedisVersionPin = FindRedisProperties(directoryPackagesProps, "PackageVersion")
                .Single().Attribute("Version") is not null;

            if (projectHasRedisVersionPin)
            {
                throw new InvalidOperationException($"File {appHostCsprojPath} unexpectedly contains a version-pinned PackageReference for Aspire.Hosting.Redis");
            }
            if (!directoryPackagesHasRedisVersionPin)
            {
                throw new InvalidOperationException($"File {directoryPackagesPropsPath} unexpectedly does not contain the central PackageVersion for Aspire.Hosting.Redis");
            }
        }

        // Verify dotnet restore succeeds (would fail with NU1008 if AppHost.csproj contained a version)
        await auto.TypeAsync($"dotnet restore \"{containerAppHostCsprojPath}\"");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromSeconds(120));
    }

    /// <summary>
    /// Regression test for https://github.com/microsoft/aspire/issues/22073: a file-based
    /// AppHost under CPM declares <c>#:package Aspire.Hosting.AppHost</c> without a version
    /// (NuGet rejects an inline version with NU1008), and has no <c>#:sdk</c> directive.
    /// The CLI must still discover it and be able to start it.
    /// </summary>
    [CaptureWorkspaceOnFailure]
    [Fact]
    public async Task VersionlessFileBasedAppHostIsDiscoveredAndStarts()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // Scaffold with `aspire init` so the package versions, NuGet.config, and channel
        // match whatever CLI build is under test, rather than hard-coding a version.
        await auto.RunCommandAsync(
            "aspire init --file-based --language csharp --non-interactive --suppress-agent-init",
            counter,
            TimeSpan.FromMinutes(2));

        var appHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs");
        var directoryPackagesPropsPath = Path.Combine(workspace.WorkspaceRoot.FullName, "Directory.Packages.props");

        // Convert the generated AppHost to CPM: move each "#:package <Id>@<Version>" version
        // into Directory.Packages.props and leave a versionless "#:package <Id>" directive.
        var originalSource = File.ReadAllText(appHostPath);
        var packageDirectiveRegex = new Regex(
            @"^#:package[\t ]+(?<id>[a-zA-Z0-9\._]+)@(?<version>[^\s]+)[\t ]*\r?$",
            RegexOptions.Multiline);
        var packageVersions = packageDirectiveRegex.Matches(originalSource)
            .Select(m => (Id: m.Groups["id"].Value, Version: m.Groups["version"].Value))
            .ToList();
        Assert.Contains(packageVersions, p => p.Id == "Aspire.Hosting.AppHost");

        var cpmSource = packageDirectiveRegex.Replace(originalSource, m => $"#:package {m.Groups["id"].Value}");
        Assert.Matches(@"(?m)^#:package Aspire\.Hosting\.AppHost\r?$", cpmSource);
        Assert.DoesNotContain("#:sdk", cpmSource);
        Assert.DoesNotContain("#:package Aspire.Hosting.AppHost@", cpmSource);
        File.WriteAllText(appHostPath, cpmSource);

        var packageVersionItems = string.Join(
            Environment.NewLine,
            packageVersions.Select(p => $"""        <PackageVersion Include="{p.Id}" Version="{p.Version}" />"""));
        File.WriteAllText(directoryPackagesPropsPath, $"""
            <Project>
                <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                </PropertyGroup>
                <ItemGroup>
            {packageVersionItems}
                </ItemGroup>
            </Project>
            """);

        // Discovery: before the fix, `aspire ls` returned [] for a versionless directive.
        await auto.RunCommandAsync("aspire ls --format json > ls.json", counter, TimeSpan.FromMinutes(1));
        var lsOutput = File.ReadAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "ls.json"));
        var candidates = Assert.IsType<JsonArray>(JsonNode.Parse(lsOutput));
        Assert.Collection(
            candidates,
            candidate => Assert.EndsWith("/apphost.cs", candidate?["path"]?.GetValue<string>()));

        // Startup: before the fix, `--apphost apphost.cs` failed with "The --apphost option
        // specified a project that does not exist." A successful start also proves the
        // versionless directives restore through Directory.Packages.props.
        await auto.AspireStartAsync(counter, apphost: "apphost.cs", additionalArgs: "--non-interactive");
        await auto.AspireStopAsync(counter);
    }
}
