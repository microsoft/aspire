// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.JavaScript.Tests;

public class WorkspaceValidationTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task PublishFlagsMemberNameTypo()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = CreatePnpmWorkspace(tempDir.Path);

        var workspace = builder.AddPnpmWorkspace("ws", root);
        // 'web-typo' is not a declared member (the member package.json declares "web").
        var app = workspace.AddJavaScriptApp("web", "web-typo", "packages/web").WithBuildScript("build");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("web-typo", ex.Message);
        Assert.Contains("not a declared workspace member", ex.Message);
        // The message lists the declared member names so the user can fix the typo.
        Assert.Contains("web", ex.Message);
    }

    [Fact]
    public async Task PublishFlagsPackageManagerLockfileMismatch()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A pnpm workspace whose only lockfile is yarn.lock — the configured PM (pnpm) disagrees.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("yarn lockfile", ex.Message);
        Assert.Contains("pnpm", ex.Message);
    }

    [Fact]
    public async Task PublishToleratesExtraLockfileWhenConfiguredManagerMatches()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A pnpm workspace whose root also carries a stray yarn.lock. The configured PM (pnpm) has its own
        // matching lockfile, so the extra one is tolerated: pnpm ignores yarn.lock at install time.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        // Should not throw — validation passes because the configured pnpm lockfile is present.
        var manifest = await ManifestUtils.GetManifest(app.Resource, tempDir.Path);
        Assert.NotNull(manifest);
    }

    [Fact]
    public async Task PublishFlagsLockfilesWhenNoneMatchConfiguredManager()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A pnpm workspace whose only lockfiles are yarn.lock + bun.lock — neither matches the configured
        // pnpm manager, so a --frozen-lockfile install would have no valid lockfile to honor.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        File.WriteAllText(Path.Combine(root, "bun.lock"), string.Empty);
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("none match the configured package manager", ex.Message);
        Assert.Contains("pnpm", ex.Message);
    }

    [Fact]
    public async Task PublishFlagsMissingScript()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // The member declares only a "build" script, but the app references "compile".
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("compile");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("compile", ex.Message);
        Assert.Contains("does not declare", ex.Message);
    }

    [Fact]
    public async Task PublishAggregatesMultipleProblems()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // Two problems at once: a yarn lockfile under a pnpm workspace AND a typo'd member name.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web-typo", "packages/web").WithBuildScript("build");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        // The workspace root is a per-run temp directory; replace it with a stable token so the
        // aggregated-message snapshot is deterministic across machines/runs.
        var scrubbed = ex.Message.Replace(workspace.Resource.WorkingDirectory, "{WorkspaceRoot}");
        await Verify(scrubbed);
    }

    [Fact]
    public async Task PublishValidatesMembersReplacedByContainerInModel()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = CreatePnpmWorkspace(tempDir.Path);

        var workspace = builder.AddPnpmWorkspace("ws", root);
        workspace.AddJavaScriptApp("web", "web-typo", "packages/web").WithBuildScript("build");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // PublishAsDockerFile replaced the member app with a container resource that shares its annotations,
        // so the real model has no JavaScriptAppResource left for the validator to find by type.
        Assert.Empty(appModel.Resources.OfType<JavaScriptAppResource>());
        var container = Assert.Single(appModel.Resources, r => r.Name == "web");
        var dockerfileBuild = container.Annotations.OfType<DockerfileBuildAnnotation>().Single();

        var factoryContext = new DockerfileFactoryContext
        {
            Services = app.Services,
            Resource = container,
            CancellationToken = TestContext.Current.CancellationToken
        };

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => dockerfileBuild.EmitDockerfileArtifactsAsync(factoryContext, Path.Combine(tempDir.Path, "web.Dockerfile")));

        Assert.Contains("web-typo", ex.Message);
        Assert.Contains("not a declared workspace member", ex.Message);
    }

    [Fact]
    public async Task RunModeFlagsMemberNameTypoAtBeforeStart()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var root = CreatePnpmWorkspace(tempDir.Path);

        var workspace = builder.AddPnpmWorkspace("ws", root);
        workspace.AddJavaScriptApp("web", "web-typo", "packages/web").WithBuildScript("build");

        using var app = builder.Build();

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ExecuteBeforeStartHooksAsync(app, CancellationToken.None));

        Assert.Contains("web-typo", ex.Message);
        Assert.Contains("not a declared workspace member", ex.Message);
    }

    [Fact]
    public async Task RunModeFlagsUnknownBuildDependency()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);

        var root = CreatePnpmWorkspace(tempDir.Path);
        CreateMember(root, "ui", """{ "name": "ui", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        // 'ui-typo' is not a member. Dependency builds only execute in publish mode, but the name check
        // still runs on `aspire run` so the typo surfaces early.
        workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildDependencies("ui", "ui-typo");

        using var app = builder.Build();

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ExecuteBeforeStartHooksAsync(app, CancellationToken.None));

        Assert.Contains("build dependency 'ui-typo'", ex.Message);
        Assert.Contains("not a declared workspace member", ex.Message);
        Assert.DoesNotContain("build dependency 'ui'", ex.Message);
    }

    [Fact]
    public async Task PublishFlagsUnknownBuildDependency()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = CreatePnpmWorkspace(tempDir.Path);

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .WithBuildDependency("database");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("build dependency 'database'", ex.Message);
        Assert.Contains("not a declared workspace member", ex.Message);
    }

    [Fact]
    public async Task PublishFlagsBuildDependencyMissingScript()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = CreatePnpmWorkspace(tempDir.Path);
        // 'database' has no "build" script, which is the script it inherits from the app by default.
        CreateMember(root, "database", """{ "name": "database", "scripts": { "generate": "prisma generate" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .WithBuildDependencies("database");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("build dependency 'database' with script 'build'", ex.Message);
        Assert.Contains("Declared scripts: generate", ex.Message);
    }

    [Fact]
    public async Task PublishAcceptsBuildDependencyWithOverriddenScript()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = CreatePnpmWorkspace(tempDir.Path);
        CreateMember(root, "database", """{ "name": "database", "scripts": { "generate": "prisma generate" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .WithBuildDependency("database", "generate");

        var manifest = await ManifestUtils.GetManifest(app.Resource, tempDir.Path);
        Assert.NotNull(manifest);
    }

    [Theory]
    [InlineData("yarnrc")]
    [InlineData("yarnDir")]
    [InlineData("packageManager")]
    public async Task PublishFlagsYarnBerryWithPackageScript(string berryMarker)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // Each marker on its own identifies Yarn Berry, whose production install (`yarn install --production`
        // in the generated Dockerfile) does not exist, so PublishAsPackageScript is rejected up front.
        var root = CreateYarnWorkspace(tempDir.Path, packageManager: berryMarker == "packageManager" ? "yarn@4.5.0" : null);
        switch (berryMarker)
        {
            case "yarnrc":
                File.WriteAllText(Path.Combine(root, ".yarnrc.yml"), "nodeLinker: node-modules\n");
                break;
            case "yarnDir":
                Directory.CreateDirectory(Path.Combine(root, ".yarn"));
                break;
        }

        var app = builder.AddYarnWorkspace("ws", root).AddJavaScriptApp("api", "api", "packages/api")
            .WithBuildScript("build")
            .PublishAsPackageScript("start");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains(
            $"Workspace root '{root}' uses Yarn Berry (2+), which is not supported with PublishAsPackageScript: " +
            "the generated Dockerfile installs production dependencies with 'yarn install --production', which only Yarn classic supports. " +
            "Use a build-output publish mode (for example PublishAsNodeServer or PublishAsStaticWebsite), or provide your own Dockerfile.",
            ex.Message);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("yarn@1.22.22", true, false)]
    [InlineData("yarn@1.22.22", true, true)]
    [InlineData("yarn@4.5.0", false, false)]
    public async Task PublishAcceptsYarnWorkspaceWhenPackageScriptIsSupportedOrUnused(string? packageManager, bool publishAsPackageScript, bool hasYarnDirectory)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // Yarn classic supports `yarn install --production`, and Berry is only rejected for PublishAsPackageScript.
        // A yarn@1 pin wins over a .yarn directory, which Yarn classic writes for `yarn policies set-version`.
        var root = CreateYarnWorkspace(tempDir.Path, packageManager);
        if (hasYarnDirectory)
        {
            Directory.CreateDirectory(Path.Combine(root, ".yarn", "releases"));
        }
        var app = builder.AddYarnWorkspace("ws", root).AddJavaScriptApp("api", "api", "packages/api").WithBuildScript("build");
        if (publishAsPackageScript)
        {
            app.PublishAsPackageScript("start");
        }

        var manifest = await ManifestUtils.GetManifest(app.Resource, tempDir.Path);
        Assert.NotNull(manifest);
    }

    [Fact]
    public async Task RunModeAllowsMissingLockfileBeforeInstallerRuns()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run).WithResourceCleanUp(true);

        // A freshly cloned workspace may not have a lockfile yet before the run-mode workspace installer runs.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        CreateMember(root, "web", """{ "name": "web", "scripts": { "dev": "vite" } }""");

        builder.AddPnpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web").WithRunScript("dev");

        using var app = builder.Build();

        await ExecuteBeforeStartHooksAsync(app, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PublishFlagsMissingLockfile()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        CreateMember(root, "web", """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var app = builder.AddPnpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(app.Resource, tempDir.Path));

        Assert.Contains("has no recognized lockfile", ex.Message);
    }

    private static string CreateYarnWorkspace(string basePath, string? packageManager)
    {
        var root = Path.Combine(basePath, "ws");
        Directory.CreateDirectory(root);
        var packageManagerProperty = packageManager is null ? string.Empty : $", \"packageManager\": \"{packageManager}\"";
        File.WriteAllText(Path.Combine(root, "package.json"), $$"""{ "name": "root", "private": true, "workspaces": ["packages/*"]{{packageManagerProperty}} }""");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        CreateMember(root, "api", """{ "name": "api", "scripts": { "build": "tsc", "start": "node dist/index.js" } }""");
        return root;
    }

    private static void CreateMember(string root, string directoryName, string packageJson)
    {
        var memberDir = Path.Combine(root, "packages", directoryName);
        Directory.CreateDirectory(memberDir);
        File.WriteAllText(Path.Combine(memberDir, "package.json"), packageJson);
    }

    private static string CreatePnpmWorkspace(string basePath)
    {
        var root = Path.Combine(basePath, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build", "dev": "vite" } }""");

        return root;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}
