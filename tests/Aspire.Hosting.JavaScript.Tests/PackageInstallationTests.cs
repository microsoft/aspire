// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.JavaScript.Tests;

public class PackageInstallationTests(ITestOutputHelper outputHelper)
{
    /// <summary>
    /// This test validates that the WithNpm method creates
    /// installer resources with proper arguments and relationships.
    /// </summary>
    [Fact]
    public void WithNpm_CanBeConfiguredWithInstall()
    {
        var builder = DistributedApplication.CreateBuilder();

        var nodeApp = builder.AddJavaScriptApp("nodeApp", "./test-app");
        var nodeApp2 = builder.AddJavaScriptApp("nodeApp2", "./test-app-2");

        // Test that both configurations can be set up without errors
        nodeApp.WithNpm(install: true); // Uses npm install
        nodeApp2.WithNpm(install: false);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var nodeResources = appModel.Resources.OfType<JavaScriptAppResource>().ToList();
        var installerResources = appModel.Resources.OfType<JavaScriptInstallerResource>().ToList();

        Assert.Equal(2, nodeResources.Count);
        // Both should have installer resources now
        Assert.Equal(2, installerResources.Count);
        Assert.All(nodeResources, resource => Assert.Equal("npm", resource.Command));

        // Verify the installer exists for nodeApp
        var nodeAppInstallResource = installerResources.Single(r => r.Name == "nodeApp-installer");
        Assert.NotNull(nodeAppInstallResource);
        // Should NOT have explicit start annotation
        Assert.False(nodeAppInstallResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));

        // Verify installer exists for nodeApp2 but with explicit start
        var nodeApp2InstallResource = installerResources.Single(r => r.Name == "nodeApp2-installer");
        Assert.NotNull(nodeApp2InstallResource);
        // Should have explicit start annotation
        Assert.True(nodeApp2InstallResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public void WithNpm_ExcludedFromPublishMode()
    {
        var builder = DistributedApplication.CreateBuilder(["Publishing:Publisher=manifest", "Publishing:OutputPath=./publish"]);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithNpm(install: true);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources, r => r.Name == "test-app");

        // Verify NO installer resource was created in publish mode
        var installerResources = appModel.Resources.OfType<JavaScriptInstallerResource>().ToList();
        Assert.Empty(installerResources);

        // Verify no wait annotations were added
        Assert.False(nodeResource.TryGetAnnotationsOfType<WaitAnnotation>(out _));
    }

    [Fact]
    public async Task WithYarn_CreatesInstallerWhenInstallIsTrue()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithYarn(install: true);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with yarn command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("yarn", nodeResource.Command);

        // Verify the package manager annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager));
        Assert.Equal("yarn", packageManager.ExecutableName);
        Assert.Equal("run", packageManager.ScriptCommand);

        // Verify the install command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["install"], installAnnotation.Args);

        // Verify the run command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runAnnotation));
        Assert.Equal("dev", runAnnotation.ScriptName);

        // Verify the build command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildAnnotation));
        Assert.Equal("build", buildAnnotation.ScriptName);

        // Verify the installer resource was created
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public async Task WithYarn_DoesNotCreateInstallerWhenInstallIsFalse()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithYarn(install: false);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with yarn command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("yarn", nodeResource.Command);

        // Verify annotations are set
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var _));
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var _));
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var _));

        // Verify installer resource WAS created (new behavior)
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
        
        // Verify it has explicit start annotation
        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public async Task WithPnpm_CreatesInstallerWhenInstallIsTrue()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithPnpm(install: true);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with pnpm command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("pnpm", nodeResource.Command);

        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager));
        Assert.Equal("pnpm", packageManager.ExecutableName);
        Assert.Equal("run", packageManager.ScriptCommand);

        // Verify the install command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["install"], installAnnotation.Args);

        // Verify the run command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runAnnotation));
        Assert.Equal("dev", runAnnotation.ScriptName);

        // Verify the build command annotation
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildAnnotation));
        Assert.Equal("build", buildAnnotation.ScriptName);
        Assert.Empty(buildAnnotation.Args);

        // Verify the installer resource was created
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public async Task WithPnpm_DoesNotCreateInstallerWhenInstallIsFalse()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithPnpm(install: false);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with pnpm command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("pnpm", nodeResource.Command);

        // Verify annotations are set
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var _));
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var _));
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var _));

        // Verify installer resource WAS created (new behavior)
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
        
        // Verify it has explicit start annotation
        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public void WithNpm_CreatesInstallerWithCustomCommand()
    {
        var builder = DistributedApplication.CreateBuilder();

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithNpm(installCommand: "ci", installArgs: ["--no-fund"]);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        // Verify the install command annotation with custom command
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["ci", "--no-fund"], installAnnotation.Args);

        // Verify the installer resource was created
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public void WithBuildScript_SetsCustomBuildCommand()
    {
        var builder = DistributedApplication.CreateBuilder();

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithBuildScript("bun", ["run", "build:prod"]);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        // Verify the build command annotation with custom command
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildAnnotation));
        Assert.Equal("bun", buildAnnotation.ScriptName);
        Assert.Equal(["run", "build:prod"], buildAnnotation.Args);
    }

    [Fact]
    public async Task WithRunScript_SetsCustomRunCommand()
    {
        var builder = DistributedApplication.CreateBuilder();

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithRunScript("start", ["--my-args"]);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        var args = await ArgumentEvaluator.GetArgumentListAsync(nodeResource);

        Assert.Collection(args,
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("start", arg),
            arg => Assert.Equal("--my-args", arg));
    }

    [Fact]
    public void WithNpmInstallWithYarnNoInstall()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddViteApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithYarn(install: false);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager));
        Assert.Equal("yarn", packageManager.ExecutableName);

        // Verify the install command annotation is correct - it should still be there
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["install"], installAnnotation.Args);

        // the installer resource SHOULD be created (new behavior)
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        
        // Verify it has explicit start annotation
        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public void WithNpmNoInstallWithYarnInstall()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddViteApp("test-app", "./test-app")
            .WithNpm(install: false)
            .WithYarn(install: true);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager));
        Assert.Equal("yarn", packageManager.ExecutableName);

        // Verify the install command annotation is correct - it should still be there
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["install"], installAnnotation.Args);

        // the installer resource should be created
        Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
    }

    [Fact]
    public async Task WithNpmInstallWithYarnInstall()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        builder.AddViteApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithYarn(install: true);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager));
        Assert.Equal("yarn", packageManager.ExecutableName);

        // Verify the install command annotation is correct - it should still be there
        Assert.True(nodeResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installAnnotation));
        Assert.Equal(["install"], installAnnotation.Args);

        // a single installer resource should be created
        var installer = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("yarn", installer.Command);
    }

    [Fact]
    public void WithNpm_DefaultInstallsPackages()
    {
        var builder = DistributedApplication.CreateBuilder();

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithNpm(); // Using default parameter (should be install: true)

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with npm command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("npm", nodeResource.Command);

        // Verify the installer resource was created by default
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public async Task WithYarn_DefaultInstallsPackages()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithYarn(); // Using default parameter (should be install: true)

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with yarn command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("yarn", nodeResource.Command);

        // Verify the installer resource was created by default
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public async Task WithPnpm_DefaultInstallsPackages()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        nodeApp.WithPnpm(); // Using default parameter (should be install: true)

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with pnpm command
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("pnpm", nodeResource.Command);

        // Verify the installer resource was created by default
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public void AddViteApp_DefaultInstallsPackages()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddViteApp("test-app", "./test-app");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify the JavaScriptApp resource exists with npm command (default package manager)
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        Assert.Equal("npm", nodeResource.Command);

        // Verify the installer resource was created by default for ViteApp
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("test-app-installer", installerResource.Name);
    }

    [Fact]
    public void WithNpm_DefaultsArgsInPublishMode()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "package-lock.json"), "empty");

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithNpm();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["ci"], installCommand.Args);
    }

    [Fact]
    public void WithNpm_CanChangeInstallCommandAndArgs()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", "./test-app")
            .WithNpm(installCommand: "myinstall", installArgs: ["--no-fund"]);

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["myinstall", "--no-fund"], installCommand.Args);
    }

    [Fact]
    public void WithYarn_DefaultsArgsInPublishMode()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "yarn.lock"), "empty");

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithYarn();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["install", "--frozen-lockfile"], installCommand.Args);

        var app2 = builder.AddViteApp("test-app2", workspace.Path)
            .WithYarn(installArgs: ["--immutable-cache"]);

        Assert.True(app2.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out installCommand));
        Assert.Equal(["install", "--immutable-cache"], installCommand.Args);
    }

    [Fact]
    public void WithYarn_ReturnsImmutable_WhenYarnRcYmlExists()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "yarn.lock"), "empty");
        File.WriteAllText(Path.Combine(workspace.Path, ".yarnrc.yml"), "empty");

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithYarn();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["install", "--immutable"], installCommand.Args);
    }

    [Fact]
    public void WithYarn_ReturnsImmutable_WhenYarnReleasesDirExists()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "yarn.lock"), "empty");
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".yarn", "releases"));

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithYarn();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["install", "--immutable"], installCommand.Args);
    }

    [Fact]
    public void WithPnpm_DefaultsArgsInPublishMode()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "pnpm-lock.yaml"), "empty");

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithPnpm();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["install", "--frozen-lockfile"], installCommand.Args);
    }

    [Fact]
    public void WithBun_DefaultsArgsInPublishMode()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, "bun.lock"), "empty");

        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var app = builder.AddViteApp("test-app", workspace.Path)
            .WithBun();

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand));
        Assert.Equal(["install", "--frozen-lockfile"], installCommand.Args);
    }

    [Fact]
    public void InstallerResourceHasNameValidationPolicyAnnotation()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddJavaScriptApp("nodeApp", "./test-app")
            .WithNpm(install: true);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.True(installerResource.TryGetLastAnnotation<NameValidationPolicyAnnotation>(out var policy));
        Assert.Same(NameValidationPolicyAnnotation.None, policy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallerIsDeferredWhenParentUsesExplicitStart(bool explicitStartBeforePackageManager)
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app");
        if (explicitStartBeforePackageManager)
        {
            nodeApp.WithExplicitStart().WithNpm(install: true);
        }
        else
        {
            nodeApp.WithNpm(install: true).WithExplicitStart();
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var nodeResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());

        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
        Assert.Contains(nodeResource.Annotations.OfType<WaitAnnotation>(), w => w.Resource == installerResource && w.WaitType == WaitType.WaitForCompletion);
    }

    [Fact]
    public async Task InstallerIsNotDeferredWhenParentStartsAutomatically()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        builder.AddJavaScriptApp("test-app", "./test-app").WithNpm(install: true);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.False(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public async Task StartingExplicitStartParentStartsDeferredInstallerOnce()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);

        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        Assert.True(await installerStarts.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));

        // A later restart of the app must not rerun an installer that already completed.
        await PublishStateAsync(app, installerResource, KnownResourceStates.Finished);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Running);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Exited);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        Assert.False(await installerStarts.WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task StartingAppOutsideSelectedSliceStartsItsInstaller()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.Configuration["Aspire:Slice"] = "backend";
        builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithSlices(frontendSlice);

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        Assert.True(nodeApp.Resource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));

        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);

        Assert.True(await installerStarts.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppExcludedFromSlicesKeepsItsInstallerStartup(bool install)
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.Configuration["Aspire:Slice"] = "backend";
        builder.AddSlice("backend");

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: install)
            .ExcludeFromSlices();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        Assert.False(nodeApp.Resource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
        // The installer follows its exempt app, so selection doesn't defer it. install: false still leaves it manual.
        Assert.Equal(!install, installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
    }

    [Fact]
    public async Task StartingAppOutsideSelectedSliceDoesNotStartDisabledInstaller()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.Configuration["Aspire:Slice"] = "backend";
        builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: false)
            .WithSlices(frontendSlice);

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);

        Assert.False(await installerStarts.WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task StartingParentBeforeInstallerStateIsPublishedStillStartsInstaller()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, nodeApp.Resource);

        // Resources are initialized concurrently, so the parent can start before the installer has published any state.
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await InitializeResourceAsync(app, installerResource);

        Assert.True(await installerStarts.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Fact]
    public async Task ParentMovingFromStartingToWaitingImmediatelyStillStartsInstaller()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);

        // The watcher must already be subscribed when initialization returns, or it would only see Waiting.
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Waiting);

        Assert.True(await installerStarts.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Fact]
    public async Task DeferredInstallerStartsWhenEarlierStartSubscriberWaitsForIt()
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = true);

        // BeforeResourceStartedEvent subscribers run sequentially, so this one blocks every subscriber registered
        // after it until the installer finishes.
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>(async (e, ct) =>
        {
            if (e.Resource.Name == "test-app")
            {
                var notificationService = e.Services.GetRequiredService<ResourceNotificationService>();
                await notificationService.WaitForResourceAsync("test-app-installer", KnownResourceStates.Finished, ct);
            }
        });

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerArgumentValue = (string?)null;
        var dynamicallyLoadedValue = (string?)null;
        var dynamicLoadCount = 0;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                installerArgumentValue = context.Arguments["installationMode"].Value;
                dynamicallyLoadedValue = context.Arguments["loadedMode"].Value;
                var notificationService = context.Services.GetRequiredService<ResourceNotificationService>();
                await notificationService.PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            },
            new CommandOptions
            {
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "installationMode",
                        InputType = InputType.Text,
                        Required = true,
                        Value = "default-mode"
                    },
                    new InteractionInput
                    {
                        Name = "loadedMode",
                        InputType = InputType.Text,
                        DynamicLoading = new InputLoadOptions
                        {
                            LoadCallback = context =>
                            {
                                Interlocked.Increment(ref dynamicLoadCount);
                                context.Input.Value = "loaded-mode";
                                return Task.CompletedTask;
                            }
                        }
                    }
                ]
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);

        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        // The orchestrator publishes the Starting state before it raises BeforeResourceStartedEvent.
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        await eventing.PublishAsync(new BeforeResourceStartedEvent(nodeApp.Resource, app.Services)).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.Equal("default-mode", installerArgumentValue);
        Assert.Equal("loaded-mode", dynamicallyLoadedValue);
        Assert.Equal(1, dynamicLoadCount);
    }

    [Fact]
    public async Task ConcurrentInstallerStartCommandsDoNotStartInstallerTwice()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installerStartCount = 0;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                Interlocked.Increment(ref installerStartCount);
                startEntered.TrySetResult();
                await completeStart.Task.WaitAsync(context.CancellationToken);
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var manualStart = commandService.ExecuteCommandAsync(installerResource, KnownResourceCommands.StartCommand);
        await startEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        // Starting the parent queues the installer's start while the manual command still sees NotStarted.
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);

        // Queue the same command directly as the watcher does, before releasing the manual start.
        var parentTriggeredStart = commandService.ExecuteCommandAsync(installerResource, KnownResourceCommands.StartCommand);

        completeStart.TrySetResult();
        await Task.WhenAll(manualStart, parentTriggeredStart);

        Assert.Equal(1, installerStartCount);
    }

    [Fact]
    public async Task ConcurrentManualStartsBypassWaitingWithoutRerunningInstaller()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var firstStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeFirstStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeWaitingStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installerStartCount = 0;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                var startNumber = Interlocked.Increment(ref installerStartCount);
                if (startNumber == 1)
                {
                    firstStartEntered.TrySetResult();
                    await completeFirstStart.Task.WaitAsync(context.CancellationToken);
                }
                else if (startNumber == 2)
                {
                    waitingStartEntered.TrySetResult();
                    await completeWaitingStart.Task.WaitAsync(context.CancellationToken);
                }

                return CommandResults.Success();
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var firstStart = commandService.ExecuteCommandAsync(installerResource, KnownResourceCommands.StartCommand);
        await firstStartEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        Task<ExecuteCommandResult>? waitingStart = null;

        try
        {
            await PublishStateAsync(app, installerResource, KnownResourceStates.Waiting);

            waitingStart = commandService.ExecuteCommandAsync(installerResource, KnownResourceCommands.StartCommand);
            await waitingStartEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

            var concurrentStart = await commandService.ExecuteCommandAsync(
                installerResource,
                KnownResourceCommands.StartCommand).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

            Assert.True(concurrentStart.Success);
            Assert.Equal(2, installerStartCount);
        }
        finally
        {
            completeFirstStart.TrySetResult();
            completeWaitingStart.TrySetResult();
            await firstStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
            if (waitingStart is not null)
            {
                await waitingStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCanceledInstallerStartFailsToStartResource(bool canceled)
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            _ => Task.FromResult(new ExecuteCommandResult
            {
                Success = false,
                Canceled = canceled,
                Message = canceled ? "Canceled" : "Rejected"
            }));

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var notificationService = app.Services.GetRequiredService<ResourceNotificationService>();
        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var result = await commandService.ExecuteCommandAsync(
            installerResource.Name,
            KnownResourceCommands.StartCommand,
            new ResourceCommandExecutionOptions { NonInteractive = true },
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        var failedInstallerEvent = await notificationService.WaitForResourceAsync(
            installerResource.Name,
            e => e.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.False(result.Success);
        Assert.Equal(canceled, result.Canceled);
        Assert.Equal(KnownResourceStates.FailedToStart, failedInstallerEvent.Snapshot.State?.Text);
    }

    [Fact]
    public async Task ManualInstallerStartCanRetryAfterFailure()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStartCount = 0;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                if (Interlocked.Increment(ref installerStartCount) == 1)
                {
                    return new ExecuteCommandResult { Success = false, Message = "First attempt failed." };
                }

                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, snapshot => snapshot with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var notificationService = app.Services.GetRequiredService<ResourceNotificationService>();
        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var firstAttempt = await commandService.ExecuteCommandAsync(
            installerResource,
            KnownResourceCommands.StartCommand).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        await notificationService.WaitForResourceAsync(
            installerResource.Name,
            e => e.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        var retry = await commandService.ExecuteCommandAsync(
            installerResource,
            KnownResourceCommands.StartCommand).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        var finishedInstallerEvent = await notificationService.WaitForResourceAsync(
            installerResource.Name,
            e => e.Snapshot.State?.Text == KnownResourceStates.Finished,
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.False(firstAttempt.Success);
        Assert.True(retry.Success);
        Assert.Equal(2, installerStartCount);
        Assert.Equal(KnownResourceStates.Finished, finishedInstallerEvent.Snapshot.State?.Text);
    }

    [Fact]
    public async Task InstallerStartWrapperPreservesProgressAndDefaultArguments()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var parentProgress = new CommandProgressOptions { Message = "Starting app", HideCancelButton = true };
        builder.CreateResourceBuilder(nodeApp.Resource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            _ => Task.FromResult(CommandResults.Success()),
            new CommandOptions { Progress = parentProgress });

        var argumentValue = (string?)null;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                argumentValue = context.Arguments["installationMode"].Value;
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, snapshot => snapshot with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            },
            new CommandOptions
            {
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "installationMode",
                        InputType = InputType.Text,
                        Required = true,
                        Value = "default-mode"
                    }
                ],
                Progress = new CommandProgressOptions { Message = "Installing packages" }
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var wrappedParentStart = nodeApp.Resource.Annotations
            .OfType<ResourceCommandAnnotation>()
            .Single(command => command.Name == KnownResourceCommands.StartCommand);
        Assert.Same(parentProgress, wrappedParentStart.Progress);
        Assert.True(wrappedParentStart.Progress?.HideCancelButton);

        var wrappedCommand = installerResource.Annotations
            .OfType<ResourceCommandAnnotation>()
            .Single(command => command.Name == KnownResourceCommands.StartCommand);
        Assert.Equal("Installing packages", wrappedCommand.Progress?.Message);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var result = await commandService.ExecuteCommandAsync(
            installerResource,
            KnownResourceCommands.StartCommand).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.True(result.Success);
        Assert.Equal("default-mode", argumentValue);
    }

    [Fact]
    public async Task DeferredInstallerValidationFailureMarksInstallerFailedToStart()
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = true);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var validationInvoked = false;
        var startCallbackInvoked = false;
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            _ =>
            {
                startCallbackInvoked = true;
                return Task.FromResult(CommandResults.Success());
            },
            new CommandOptions
            {
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "installationMode",
                        InputType = InputType.Text,
                        Required = true,
                        Value = "invalid"
                    }
                ],
                ValidateArguments = context =>
                {
                    validationInvoked = true;
                    context.AddValidationError("installationMode", "The value is invalid.");
                    return Task.CompletedTask;
                }
            });

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);

        var notificationService = app.Services.GetRequiredService<ResourceNotificationService>();
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        var failedInstallerEvent = await notificationService.WaitForResourceAsync(
            installerResource.Name,
            e => e.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.True(validationInvoked);
        Assert.False(startCallbackInvoked);
        Assert.Equal(KnownResourceStates.FailedToStart, failedInstallerEvent.Snapshot.State?.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredInstallerPreservesParentStartInteractivity(bool nonInteractive)
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = false);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                installerStarted.TrySetResult(context.Services.GetRequiredService<IInteractionService>().IsAvailable);
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        builder.CreateResourceBuilder(nodeApp.Resource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
                await notifications.PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.Starting });
                return CommandResults.Success();
            });

        builder.Configuration["ASPIRE_INTERACTIVITY_ENABLED"] = "true";
        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        app.Services.GetRequiredService<InteractionServiceConsumerState>().Ready = true;
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.NotStarted);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        var result = await commandService.ExecuteCommandAsync(
            nodeApp.Resource.Name,
            KnownResourceCommands.StartCommand,
            new ResourceCommandExecutionOptions { NonInteractive = nonInteractive },
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.True(result.Success);

        await InitializeResourceAsync(app, installerResource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        Assert.Equal(!nonInteractive, await installerStarted.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Fact]
    public async Task DeferredInstallerUsesRetryContextAfterCanceledParentStart()
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = false);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var firstParentStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStartCount = 0;

        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                installerStarted.TrySetResult(context.Services.GetRequiredService<IInteractionService>().IsAvailable);
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        builder.CreateResourceBuilder(nodeApp.Resource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                if (Interlocked.Increment(ref parentStartCount) == 1)
                {
                    firstParentStartEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                }

                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.Starting });
                return CommandResults.Success();
            });

        builder.Configuration["ASPIRE_INTERACTIVITY_ENABLED"] = "true";
        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        app.Services.GetRequiredService<InteractionServiceConsumerState>().Ready = true;
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.NotStarted);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        using var cancellationTokenSource = new CancellationTokenSource();
        var canceledStart = commandService.ExecuteCommandAsync(
            nodeApp.Resource.Name,
            KnownResourceCommands.StartCommand,
            new ResourceCommandExecutionOptions { NonInteractive = false },
            cancellationTokenSource.Token);
        await firstParentStartEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        cancellationTokenSource.Cancel();

        var canceledResult = await canceledStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        Assert.False(canceledResult.Success);
        Assert.True(canceledResult.Canceled);

        var retryResult = await commandService.ExecuteCommandAsync(
            nodeApp.Resource.Name,
            KnownResourceCommands.StartCommand,
            new ResourceCommandExecutionOptions { NonInteractive = true },
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.True(retryResult.Success);

        Assert.False(await installerStarted.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Fact]
    public async Task DeferredInstallerPreservesContextWhenParentStartFailsAfterStarting()
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = false);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                installerStarted.TrySetResult(context.Services.GetRequiredService<IInteractionService>().IsAvailable);
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        builder.CreateResourceBuilder(nodeApp.Resource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
                await notifications.PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.Starting });
                await notifications.PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.FailedToStart });
                return new ExecuteCommandResult { Success = false, Message = "Startup failed." };
            });

        builder.Configuration["ASPIRE_INTERACTIVITY_ENABLED"] = "true";
        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        app.Services.GetRequiredService<InteractionServiceConsumerState>().Ready = true;
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.NotStarted);

        var result = await app.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(
            nodeApp.Resource.Name,
            KnownResourceCommands.StartCommand,
            new ResourceCommandExecutionOptions { NonInteractive = true },
            CancellationToken.None).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.False(result.Success);
        Assert.False(result.Canceled);

        await InitializeResourceAsync(app, installerResource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        Assert.False(await installerStarted.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    [Fact]
    public async Task DeferredInstallerUsesContextFromParentStartThatPublishesFirst()
    {
        var builder = TestDistributedApplicationBuilder.Create(options => options.DisableDashboard = false);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var firstParentStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondParentStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstParentStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondParentStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStartCount = 0;

        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                installerStarted.TrySetResult(context.Services.GetRequiredService<IInteractionService>().IsAvailable);
                await context.Services.GetRequiredService<ResourceNotificationService>()
                    .PublishUpdateAsync(installerResource, s => s with { State = KnownResourceStates.Finished });
                return CommandResults.Success();
            });

        builder.CreateResourceBuilder(nodeApp.Resource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            async context =>
            {
                var startNumber = Interlocked.Increment(ref parentStartCount);
                var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
                if (startNumber == 1)
                {
                    firstParentStartEntered.TrySetResult();
                    await releaseFirstParentStart.Task.WaitAsync(context.CancellationToken);
                    await notifications.PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.Exited });
                }
                else
                {
                    secondParentStartEntered.TrySetResult();
                    await releaseSecondParentStart.Task.WaitAsync(context.CancellationToken);
                }

                await notifications.PublishUpdateAsync(nodeApp.Resource, s => s with { State = KnownResourceStates.Starting });
                return CommandResults.Success();
            });

        builder.Configuration["ASPIRE_INTERACTIVITY_ENABLED"] = "true";
        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        app.Services.GetRequiredService<InteractionServiceConsumerState>().Ready = true;
        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.NotStarted);

        var commandService = app.Services.GetRequiredService<ResourceCommandService>();
        Task<ExecuteCommandResult>? firstStart = null;
        Task<ExecuteCommandResult>? secondStart = null;
        try
        {
            firstStart = commandService.ExecuteCommandAsync(
                nodeApp.Resource.Name,
                KnownResourceCommands.StartCommand,
                new ResourceCommandExecutionOptions { NonInteractive = true },
                CancellationToken.None);
            await firstParentStartEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

            secondStart = commandService.ExecuteCommandAsync(
                nodeApp.Resource.Name,
                KnownResourceCommands.StartCommand,
                new ResourceCommandExecutionOptions { NonInteractive = false },
                CancellationToken.None);
            await secondParentStartEntered.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

            releaseSecondParentStart.TrySetResult();
            Assert.True(await installerStarted.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
            Assert.True((await secondStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan)).Success);

            releaseFirstParentStart.TrySetResult();
            Assert.True((await firstStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan)).Success);
        }
        finally
        {
            releaseFirstParentStart.TrySetResult();
            releaseSecondParentStart.TrySetResult();

            if (firstStart is not null)
            {
                await firstStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
            }

            if (secondStart is not null)
            {
                await secondStart.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
            }
        }
    }

    [Fact]
    public async Task StartingParentDoesNotStartInstallerDisabledWithInstallFalse()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: false)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, nodeApp.Resource);

        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        Assert.False(await installerStarts.WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task StartingParentDoesNotStartManualInstallerTheParentWaitsFor()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: false)
            .WithExplicitStart();

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());

        // The app author left the installer manual but still wants the app to wait for it.
        nodeApp.WaitForCompletion(builder.CreateResourceBuilder(installerResource));
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);
        await InitializeResourceAsync(app, nodeApp.Resource);

        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);

        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));
        Assert.False(await installerStarts.WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task InstallerIsDeferredWhenParentUsesExplicitStartInLaterBeforeStartCallback()
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var nodeApp = builder.AddJavaScriptApp("test-app", "./test-app")
            .WithNpm(install: true);

        // Registered after WithNpm, so it runs after the installer's own OnBeforeStart callback.
        builder.OnBeforeStart((_, _) =>
        {
            nodeApp.WithExplicitStart();
            return Task.CompletedTask;
        });

        var installerResource = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>());
        var installerStarts = TrackInstallerStarts(builder, installerResource);

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, CancellationToken.None);

        Assert.True(installerResource.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _));

        await InitializeResourceAsync(app, installerResource);
        await InitializeResourceAsync(app, nodeApp.Resource);
        await PublishStateAsync(app, installerResource, KnownResourceStates.NotStarted);
        await PublishStateAsync(app, nodeApp.Resource, KnownResourceStates.Starting);
        Assert.True(await installerStarts.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
    }

    // Replaces the installer's start command; the returned semaphore is released once per start.
    private static SemaphoreSlim TrackInstallerStarts(IDistributedApplicationBuilder builder, JavaScriptInstallerResource installerResource)
    {
        var installerStarts = new SemaphoreSlim(0);
        builder.CreateResourceBuilder(installerResource).WithCommand(
            KnownResourceCommands.StartCommand,
            "Start",
            _ =>
            {
                installerStarts.Release();
                return Task.FromResult(CommandResults.Success());
            });

        return installerStarts;
    }

    private static Task InitializeResourceAsync(DistributedApplication app, IResource resource)
    {
        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        var initializeEvent = new InitializeResourceEvent(
            resource,
            eventing,
            app.Services.GetRequiredService<ResourceLoggerService>(),
            app.Services.GetRequiredService<ResourceNotificationService>(),
            app.Services);

        return eventing.PublishAsync(initializeEvent);
    }

    private static Task PublishStateAsync(DistributedApplication app, IResource resource, string state) =>
        app.Services.GetRequiredService<ResourceNotificationService>().PublishUpdateAsync(resource, s => s with { State = state });

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}