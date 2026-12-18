// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.JavaScript.Tests;

public class WorkspaceTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task VerifyPnpmWorkspaceDockerfileCopiesMemberManifests()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A two-member pnpm workspace on disk: packages/web and packages/api, each with a
        // package.json (so the expander resolves them as members), plus the root pnpm-workspace.yaml
        // declaring the glob and a lockfile so the manifest layer copies it too.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfilePath = Path.Combine(tempDir.Path, "web.Dockerfile");
        var dockerfile = await File.ReadAllTextAsync(dockerfilePath);

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyPnpmWorkspaceDockerfileWhenPublishedAsPackageScript()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        // pnpm 10 is pinned and injectWorkspacePackages is set, so the member is published via
        // `pnpm deploy` into a self-contained directory (the validator requires the inject flag on pnpm 10).
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "packageManager": "pnpm@10.32.1" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n\ninjectWorkspacePackages: true\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc", "start": "node dist/index.js" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        // The build stage builds the member (and its workspace deps) then `pnpm deploy`s it to /deploy;
        // the runtime stage copies only /deploy and runs the member's script unfiltered from that root.
        var apiApp = workspace.AddJavaScriptApp("api", "api", "packages/api")
            .WithBuildScript("build")
            .PublishAsPackageScript("start");

        await ManifestUtils.GetManifest(apiApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public async Task PnpmWorkspacePackageScriptThrowsWhenInjectWorkspacePackagesMissingOnPnpm10()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        // pnpm 10 pinned but injectWorkspacePackages is NOT set: `pnpm deploy` would fail in the container,
        // so the workspace validator must reject the configuration up front.
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "packageManager": "pnpm@10.32.1" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc", "start": "node dist/index.js" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var apiApp = workspace.AddJavaScriptApp("api", "api", "packages/api")
            .WithBuildScript("build")
            .PublishAsPackageScript("start");

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() => ManifestUtils.GetManifest(apiApp.Resource, tempDir.Path));
        Assert.Contains("injectWorkspacePackages", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyPnpmWorkspaceDockerfileBuildsDependenciesWithoutForwardingBuildArgs()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        // Build args must reach only the member's own build: the dependency pre-build RUN
        // (pnpm --filter web^... run build) carries no args, the member RUN carries them.
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build", ["--mode", "production"]);

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyNpmWorkspaceDockerfileBuildsDeclaredDependenciesInOrder()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "package-lock.json"), string.Empty);

        CreateWorkspaceMember(root, "web", """{ "name": "web", "scripts": { "build": "vite build" } }""");
        CreateWorkspaceMember(root, "database", """{ "name": "@repo/database", "scripts": { "generate": "prisma generate", "build": "tsc" } }""");
        CreateWorkspaceMember(root, "ui", """{ "name": "@repo/ui", "scripts": { "build": "tsc" } }""");

        // npm has no native dependencies-first selector, so the order is declared. Expected: ONE RUN that
        // generates then builds @repo/database and builds @repo/ui (in declaration order, no build args),
        // followed by web's own build carrying its args.
        var webApp = builder.AddNpmWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build", ["--mode", "production"])
            .WithBuildDependency("@repo/database", "generate")
            .WithBuildDependencies("@repo/database", "@repo/ui");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyPnpmWorkspaceDeclaredDependenciesReplaceAutomaticDependencyBuild()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        CreateWorkspaceMember(root, "web", """{ "name": "web", "scripts": { "build": "vite build" } }""");
        CreateWorkspaceMember(root, "ui", """{ "name": "ui", "scripts": { "build": "tsc" } }""");

        // Declaring dependencies on pnpm replaces the automatic `pnpm --filter web^... run --if-present build`
        // step with exactly the declared list.
        var webApp = builder.AddPnpmWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .WithBuildDependencies("ui");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public void WithBuildDependenciesAppendsAnnotationsInDeclarationOrder()
    {
        var builder = DistributedApplication.CreateBuilder();

        var app = builder.AddNpmWorkspace("ws", "ws")
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("compile")
            .WithBuildDependency("database", "generate")
            .WithBuildDependencies("database", "ui");

        var dependencies = app.Resource.Annotations.OfType<JavaScriptBuildDependencyAnnotation>().ToArray();

        Assert.Equal(["database", "database", "ui"], dependencies.Select(d => d.WorkspaceProjectName));
        Assert.Equal(["generate", null, null], dependencies.Select(d => d.ScriptName));
    }

    [Fact]
    public void WithBuildDependencyThrowsForNonWorkspaceApp()
    {
        var builder = DistributedApplication.CreateBuilder();
        var app = builder.AddJavaScriptApp("web", "web");

        var ex = Assert.Throws<InvalidOperationException>(() => app.WithBuildDependencies("ui"));

        Assert.Contains("not a workspace application", ex.Message);
    }

    [Fact]
    public void WithBuildDependencyThrowsForSelfDependency()
    {
        var builder = DistributedApplication.CreateBuilder();
        var app = builder.AddNpmWorkspace("ws", "ws").AddJavaScriptApp("web", "web", "packages/web");

        var ex = Assert.Throws<ArgumentException>(() => app.WithBuildDependency("web"));

        Assert.Contains("its own workspace member", ex.Message);
    }

    [Theory]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyPnpmWorkspaceWithInjectedDependencyImageBuildsAgainstBuiltLibrary(bool publishAsPackageScript)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // With injectWorkspacePackages, web resolves a COPY of shared made by the install, which runs before
        // the source is copied. shared's build then writes dist/ into packages/shared only, so web's build,
        // which requires the built library, fails unless the copy is refreshed after the dependency build.
        // dedupeInjectedDeps: false forces a real copy; by default pnpm symlinks an injected package whose
        // peers match the consumer's, which would hide the problem. Pinned to pnpm 10.12.1; the lockfile was
        // generated by `pnpm install --lockfile-only` with that version for this exact fixture.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "packageManager": "pnpm@10.12.1" }""");
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\ninjectWorkspacePackages: true\ndedupeInjectedDeps: false\n");
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-lock.yaml"), """
            lockfileVersion: '9.0'

            settings:
              autoInstallPeers: true
              excludeLinksFromLockfile: false
              injectWorkspacePackages: true

            importers:

              .: {}

              packages/shared: {}

              packages/web:
                dependencies:
                  shared:
                    specifier: workspace:*
                    version: file:packages/shared

            packages:

              shared@file:packages/shared:
                resolution: {directory: packages/shared, type: directory}

            snapshots:

              shared@file:packages/shared: {}

            """);

        CreateWorkspaceMember(root, "shared", """{ "name": "shared", "version": "1.0.0", "main": "dist/index.js", "scripts": { "build": "node build.js" } }""");
        await File.WriteAllTextAsync(Path.Combine(root, "packages", "shared", "build.js"),
            "require('fs').mkdirSync('dist', { recursive: true }); require('fs').writeFileSync('dist/index.js', 'module.exports = 42;');");
        CreateWorkspaceMember(root, "web", """
            { "name": "web", "version": "1.0.0", "dependencies": { "shared": "workspace:*" },
              "scripts": { "build": "node -e \"require('fs').writeFileSync('out.txt', String(require('shared')))\"", "start": "node -e \"console.log(require('fs').readFileSync('out.txt', 'utf8'))\"" } }
            """);

        var web = builder.AddPnpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");
        if (publishAsPackageScript)
        {
            web.PublishAsPackageScript("start");
        }

        await GenerateDockerfileAndBuildImageAsync(web.Resource, root, "web", TestContext.Current.CancellationToken, async imageName =>
        {
            if (publishAsPackageScript)
            {
                // The deployed member runs its start script and prints the value its build imported.
                var run = await RunDockerCommandAsync($"run --rm {imageName}", root, TestContext.Current.CancellationToken);
                Assert.True(run.ExitCode == 0, $"Container exited with {run.ExitCode}.\nStdout: {run.Stdout}\nStderr: {run.Stderr}");
                Assert.EndsWith("42", run.Stdout.Trim());
            }
        });
    }

    [Fact]
    public async Task VerifyPnpmWorkspaceBuildSecretsAreMountedOnPackageManagerSteps()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A private registry is reached through build secrets added to the generated container: the 'npmrc'
        // secret is mounted as the user-level /root/.npmrc and any other secret is exported as an environment
        // variable, on every package-manager RUN (install, dependency build, build, deploy, prod install).
        // The project .npmrc is ordinary config and is copied like the other root manifests.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "packageManager": "pnpm@10.32.1" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n\ninjectWorkspacePackages: true\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".npmrc"), "@acme:registry=https://npm.pkg.github.com/\n");
        CreateWorkspaceMember(root, "api", """{ "name": "api", "scripts": { "build": "tsc", "start": "node dist/index.js" } }""");

        var npmrc = builder.AddParameter("npmrc", "//npm.pkg.github.com/:_authToken=secret", secret: true);
        var npmToken = builder.AddParameter("npm-token", "secret", secret: true);
        var api = builder.AddPnpmWorkspace("ws", root).AddJavaScriptApp("api", "api", "packages/api")
            .WithBuildScript("build")
            .PublishAsPackageScript("start")
            .PublishAsDockerFile(c => c.WithBuildSecret("npmrc", npmrc).WithBuildSecret("NPM_TOKEN", npmToken));

        await ManifestUtils.GetManifest(api.Resource, tempDir.Path);

        Assert.True(api.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuild));
        Assert.Collection(
            dockerfileBuild.BuildSecrets,
            secret => Assert.Equal(("npmrc", npmrc.Resource), (secret.Key, secret.Value)),
            secret => Assert.Equal(("NPM_TOKEN", npmToken.Resource), (secret.Key, secret.Value)));

        await Verify(await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile")));
    }

    [Fact]
    public async Task VerifyBunWorkspaceBuildSecretsAreMountedOnPackageManagerSteps()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // Bun installs twice (full install and the production-only install); both mount the secrets. Without a
        // build script the runtime keeps copying the build context, .npmrc included.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "bun.lock"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".npmrc"), "@acme:registry=https://npm.pkg.github.com/\n");
        CreateWorkspaceMember(root, "api", """{ "name": "api", "scripts": { "dev": "bun index.ts" } }""");

        var npmrc = builder.AddParameter("npmrc", "//npm.pkg.github.com/:_authToken=secret", secret: true);
        var api = builder.AddBunWorkspace("ws", root).AddBunApp("api", "api", "index.ts", "packages/api")
            .PublishAsDockerFile(c => c.WithBuildSecret("npmrc", npmrc));

        await ManifestUtils.GetManifest(api.Resource, tempDir.Path);

        await Verify(await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile")));
    }

    [Theory]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyNpmWorkspaceBuildSecretsReachPackageManagerButNotTheImage(bool dockerignoreExcludesNpmrc)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // npm exposes config keys to scripts as npm_config_* (observed with npm 10.9). web's build fails unless
        // the 'npmrc' secret is mounted as the user-level config and NPM_TOKEN is exported for that RUN. Neither
        // token may appear in the final image, while the project .npmrc ships and applies when the image starts
        // the app. A user-authored .dockerignore that excludes .npmrc must not break the manifest COPY. The build
        // script only checks a prefix so the full tokens never appear in the copied source.
        const string NpmrcToken = "SENTINEL_NPMRC_5f2c9e";
        const string EnvToken = "SENTINEL_ENV_8d41a7";
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "workspaces": ["packages/*"] }""");
        // Generated with `npm install --package-lock-only` (npm 10.9.9) for this exact fixture shape.
        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), """
            {
              "name": "root",
              "lockfileVersion": 3,
              "requires": true,
              "packages": {
                "": {
                  "name": "root",
                  "workspaces": [
                    "packages/*"
                  ]
                },
                "node_modules/web": {
                  "resolved": "packages/web",
                  "link": true
                },
                "packages/web": {
                  "version": "1.0.0"
                }
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(root, ".npmrc"), "aspire-project-setting=on\n");
        if (dockerignoreExcludesNpmrc)
        {
            await File.WriteAllTextAsync(Path.Combine(root, ".dockerignore"), "node_modules\n.npmrc\n");
        }

        CreateWorkspaceMember(root, "web", """
            { "name": "web", "version": "1.0.0",
              "scripts": {
                "build": "node -e \"if (process.env.npm_config_aspire_user_setting !== 'on' || !(process.env.NPM_TOKEN || '').startsWith('SENTINEL_ENV_')) { console.error('build secrets not mounted'); process.exit(1); }\"",
                "start": "node -e \"console.log('project-setting=' + process.env.npm_config_aspire_project_setting)\"" } }
            """);

        var npmrc = builder.AddParameter("npmrc", $"aspire-user-setting=on\n//registry.example.invalid/:_authToken={NpmrcToken}\n", secret: true);
        var npmToken = builder.AddParameter("npm-token", EnvToken, secret: true);
        var web = builder.AddNpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .PublishAsPackageScript("start")
            .PublishAsDockerFile(c => c.WithBuildSecret("npmrc", npmrc).WithBuildSecret("NPM_TOKEN", npmToken));

        await GenerateDockerfileAndBuildImageAsync(web.Resource, root, "web", TestContext.Current.CancellationToken, async imageName =>
        {
            var scan = await RunInImageAsync(
                imageName,
                $"test ! -e /root/.npmrc && ! grep -rqsE '{NpmrcToken}|{EnvToken}' /app /root /home /tmp && echo clean",
                root,
                TestContext.Current.CancellationToken);
            Assert.Equal("clean", scan.Trim());

            var run = await RunDockerCommandAsync($"run --rm {imageName}", root, TestContext.Current.CancellationToken);
            Assert.True(run.ExitCode == 0, $"Container exited with {run.ExitCode}.\nStdout: {run.Stdout}\nStderr: {run.Stderr}");
            Assert.EndsWith(dockerignoreExcludesNpmrc ? "project-setting=undefined" : "project-setting=on", run.Stdout.Trim());
        });
    }

    [Fact]
    public async Task VerifyBunWorkspaceBunAppDockerfileCopiesBuildOutput()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // With a build script the runtime entry point (dist/index.js) only exists in the build stage, so the
        // runtime must copy the build output (minus node_modules) and overlay the production-only install.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "bun.lock"), string.Empty);
        CreateWorkspaceMember(root, "api", """{ "name": "api", "scripts": { "dev": "bun src/index.ts", "build": "bun build ./src/index.ts --outdir dist" } }""");

        var api = builder.AddBunWorkspace("ws", root).AddBunApp("api", "api", "dist/index.js", "packages/api").WithBuildScript("build");

        await ManifestUtils.GetManifest(api.Resource, tempDir.Path);

        await Verify(await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile")));
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyBunWorkspaceBunAppImageRunsBuildOutputWithoutDevDependencies()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // api's runtime entry point is the build output dist/index.js, absent from the checkout. Its
        // dependency (shared) and devDependency (dev-only) are workspace packages so the install needs no
        // registry; the image must contain dist/index.js and shared, but not dev-only.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "workspaces": ["packages/*"] }""");
        // Generated with `bun install` (bun 1.4.2) for this exact fixture shape.
        await File.WriteAllTextAsync(Path.Combine(root, "bun.lock"), """
            {
              "lockfileVersion": 2,
              "configVersion": 1,
              "workspaces": {
                "": {
                  "name": "root",
                },
                "packages/api": {
                  "name": "api",
                  "version": "1.0.0",
                  "dependencies": {
                    "shared": "workspace:*",
                  },
                  "devDependencies": {
                    "dev-only": "workspace:*",
                  },
                },
                "packages/dev-only": {
                  "name": "dev-only",
                  "version": "1.0.0",
                },
                "packages/shared": {
                  "name": "shared",
                  "version": "1.0.0",
                },
              },
              "packages": {
                "api": ["api@workspace:packages/api"],

                "dev-only": ["dev-only@workspace:packages/dev-only"],

                "shared": ["shared@workspace:packages/shared"],
              }
            }
            """);
        CreateWorkspaceMember(root, "shared", """{ "name": "shared", "version": "1.0.0", "main": "index.js" }""");
        await File.WriteAllTextAsync(Path.Combine(root, "packages", "shared", "index.js"), "module.exports = 'shared';");
        CreateWorkspaceMember(root, "dev-only", """{ "name": "dev-only", "version": "1.0.0", "main": "index.js" }""");
        await File.WriteAllTextAsync(Path.Combine(root, "packages", "dev-only", "index.js"), "module.exports = 'dev-only';");
        CreateWorkspaceMember(root, "api", """
            { "name": "api", "version": "1.0.0",
              "scripts": { "dev": "bun src/index.ts", "build": "bun build ./src/index.ts --outdir dist --target bun --external shared" },
              "dependencies": { "shared": "workspace:*" }, "devDependencies": { "dev-only": "workspace:*" } }
            """);
        Directory.CreateDirectory(Path.Combine(root, "packages", "api", "src"));
        // --external keeps `shared` a runtime require, so starting the image also proves the production
        // node_modules overlay resolves.
        await File.WriteAllTextAsync(Path.Combine(root, "packages", "api", "src", "index.ts"), "console.log('api-ok:' + require('shared'));");

        var api = builder.AddBunWorkspace("ws", root).AddBunApp("api", "api", "dist/index.js", "packages/api").WithBuildScript("build");

        await GenerateDockerfileAndBuildImageAsync(api.Resource, root, "api", TestContext.Current.CancellationToken, async imageName =>
        {
            var run = await RunDockerCommandAsync($"run --rm {imageName}", root, TestContext.Current.CancellationToken);
            Assert.True(run.ExitCode == 0, $"Container exited with {run.ExitCode}.\nStdout: {run.Stdout}\nStderr: {run.Stderr}");
            Assert.Equal("api-ok:shared", run.Stdout.Trim());

            // Bun's isolated workspace linker places the member's links in the member's own node_modules
            // (packages/api/node_modules/shared -> ../../shared), so the production overlay must bring every
            // node_modules tree from the prod-deps stage, not only /app/node_modules.
            var deps = await RunInImageAsync(imageName, "test -e packages/api/node_modules/shared && test ! -e packages/api/node_modules/dev-only && echo deps-ok", root, TestContext.Current.CancellationToken);
            Assert.Equal("deps-ok", deps.Trim());
        });
    }

    [Fact]
    public async Task VerifyPnpmWorkspaceNestedNextJsDockerfile()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // In a workspace Next writes standalone output mirroring the workspace layout
        // (apps/web/.next/standalone/apps/web/server.js), so the runtime stage must copy the member's
        // standalone/static/public paths and start the nested server.js.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"apps/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "apps", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "dev": "next dev", "build": "next build" } }""");
        File.WriteAllText(Path.Combine(webDir, "next.config.js"), "module.exports = { output: 'standalone' };");

        var web = builder.AddPnpmWorkspace("ws", root).AddNextJsApp("web", "web", "apps/web");

        await ManifestUtils.GetManifest(web.Resource, tempDir.Path);

        await Verify(await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile")));
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyPnpmWorkspaceNestedNextJsStandaloneImageStarts()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // The build script stands in for `next build` so the image build needs no registry access. It
        // reproduces the layout a real Next 16 build produces for a workspace member (observed with
        // Next 16.5 + pnpm 10): the standalone tree mirrors the workspace, with server.js nested under the
        // member path, while .next/static and public stay in the member directory. The fake server.js
        // exits non-zero unless public and .next/static were copied next to it, which is where the real
        // server.js serves them from.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true }""");
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"apps/*\"\n");
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-lock.yaml"), """
            lockfileVersion: '9.0'

            settings:
              autoInstallPeers: true
              excludeLinksFromLockfile: false

            importers:

              .: {}

              apps/web: {}

            """);

        var webDir = Path.Combine(root, "apps", "web");
        Directory.CreateDirectory(Path.Combine(webDir, "public"));
        await File.WriteAllTextAsync(Path.Combine(webDir, "public", "hello.txt"), "hello");
        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """{ "name": "web", "version": "1.0.0", "scripts": { "dev": "next dev", "build": "node fake-next-build.js" } }""");
        await File.WriteAllTextAsync(Path.Combine(webDir, "next.config.js"), "module.exports = { output: 'standalone' };");
        await File.WriteAllTextAsync(Path.Combine(webDir, "fake-next-build.js"), """
            const fs = require('fs');
            const path = require('path');
            const standaloneApp = path.join('.next', 'standalone', 'apps', 'web');
            fs.mkdirSync(path.join(standaloneApp, '.next'), { recursive: true });
            fs.mkdirSync(path.join('.next', 'standalone', 'node_modules'), { recursive: true });
            fs.mkdirSync(path.join('.next', 'static', 'chunks'), { recursive: true });
            fs.writeFileSync(path.join('.next', 'static', 'chunks', 'main.js'), '');
            fs.writeFileSync(path.join(standaloneApp, 'server.js'), [
              "const fs = require('fs');",
              "const path = require('path');",
              "for (const f of ['public/hello.txt', '.next/static/chunks/main.js']) {",
              "  if (!fs.existsSync(path.join(__dirname, f))) { console.error('missing ' + f); process.exit(1); }",
              "}",
              "console.log('standalone-ok');",
            ].join('\n'));
            """);

        var web = builder.AddPnpmWorkspace("ws", root).AddNextJsApp("web", "web", "apps/web");

        await GenerateDockerfileAndBuildImageAsync(web.Resource, root, "web", TestContext.Current.CancellationToken, async imageName =>
        {
            // Start the image with its own entrypoint to prove `node apps/web/server.js` resolves.
            var run = await RunDockerCommandAsync($"run --rm {imageName}", root, TestContext.Current.CancellationToken);
            Assert.True(run.ExitCode == 0, $"Container exited with {run.ExitCode}.\nStdout: {run.Stdout}\nStderr: {run.Stderr}");
            Assert.Equal("standalone-ok", run.Stdout.Trim());

            // The traced node_modules must land at /app (next to the workspace-shaped tree), not under the member.
            var layout = await RunInImageAsync(imageName, "test -d /app/node_modules && test -f /app/apps/web/server.js && echo layout-ok", root, TestContext.Current.CancellationToken);
            Assert.Equal("layout-ok", layout.Trim());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".")]
    public async Task PnpmWorkspaceRootPackageCanBeAddedAsApp(string? packagePath)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // pnpm always includes the root package in the workspace, so the root is a valid member both
        // when selected by name (path derived from discovery) and with an explicit "." path.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "my-monorepo", "scripts": { "build": "vite build" } }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);
        CreateWorkspaceMember(root, "shared", """{ "name": "shared" }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var app = workspace.AddJavaScriptApp("site", "my-monorepo", packagePath).WithBuildScript("build");

        await ManifestUtils.GetManifest(app.Resource, tempDir.Path);

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var appPath));
        Assert.Equal(".", appPath.PackagePath);

        // Both selections must produce the same root-scoped build (`pnpm --filter my-monorepo run build`).
        await Verify(await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "site.Dockerfile")))
            .UseTextForParameters(packagePath is null ? "ByName" : "ExplicitRootPath");
    }

    [Theory]
    [InlineData("24", "node:24-alpine")]
    [InlineData(null, "node:20-alpine")]
    public async Task NodeWorkspaceAppResolvesNodeVersionFromMemberBeforeRoot(string? memberNvmrc, string expectedImage)
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // The Docker context of a workspace member is the workspace root, but a per-member pin must
        // still win over the root pin; without a member pin the root pin is the fallback.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "package-lock.json"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".nvmrc"), "20");
        CreateWorkspaceMember(root, "api", """{ "name": "api", "scripts": { "dev": "node server.js" } }""");
        if (memberNvmrc is not null)
        {
            File.WriteAllText(Path.Combine(root, "packages", "api", ".nvmrc"), memberNvmrc);
        }

        var workspace = builder.AddNpmWorkspace("ws", root);
        var api = workspace.AddNodeApp("api", "api", "server.js", "packages/api");

        await ManifestUtils.GetManifest(api.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile"));
        var fromImages = dockerfile.Split('\n')
            .Where(line => line.StartsWith("FROM ", StringComparison.Ordinal))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])
            .Distinct()
            .ToArray();

        Assert.Equal([expectedImage], fromImages);
    }

    [Fact]
    public async Task VerifyNpmWorkspaceDockerfileBuildsMember()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // An npm workspace declares members via the root package.json "workspaces" array.
        // A package-lock.json switches the install to `npm ci` (reproducible) in publish mode.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "package-lock.json"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddNpmWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        // npm places the workspace selector AFTER the script: `npm run build --workspace=web`.
        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyBunWorkspaceDockerfileBuildsMember()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "bun.lock"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddBunWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        // bun selects the member with `--filter web` before `run build`, on the oven/bun:1 base image.
        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyYarnWorkspaceDockerfileBuildsMember()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api", "scripts": { "build": "tsc" } }""");

        var workspace = builder.AddYarnWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        // Classic yarn selects the member with `yarn workspace web run build`.
        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyYarnPnPWorkspaceDockerfileReRunsInstallAfterSourceCopy()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // Yarn Berry / PnP: the presence of .yarnrc.yml + .yarn dir + .pnp.cjs switches the build to
        // a project-local .yarn/cache mount and re-runs `yarn install` after `COPY . .` so the
        // .pnp.cjs (which embeds absolute paths) is regenerated with the container's paths.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".yarnrc.yml"), "nodeLinker: pnp\n");
        File.WriteAllText(Path.Combine(root, ".pnp.cjs"), string.Empty);
        Directory.CreateDirectory(Path.Combine(root, ".yarn"));
        File.WriteAllText(Path.Combine(root, ".yarn", "placeholder.txt"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddYarnWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web").WithBuildScript("build");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyYarnPnPWorkspaceNodeAppDockerfileUsesYarnNodeEntrypoint()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"], "packageManager": "yarn@4.5.0" }""");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".yarnrc.yml"), "nodeLinker: pnp\n");
        File.WriteAllText(Path.Combine(root, ".pnp.cjs"), string.Empty);
        Directory.CreateDirectory(Path.Combine(root, ".yarn"));
        File.WriteAllText(Path.Combine(root, ".yarn", "placeholder.txt"), string.Empty);

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api" }""");

        var workspace = builder.AddYarnWorkspace("ws", root);
        var apiApp = workspace.AddNodeApp("api", "api", "index.js", "packages/api");

        await ManifestUtils.GetManifest(apiApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "api.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public async Task VerifyYarnPnPWorkspaceDockerfileMountsBuildSecretsOnFinalInstall()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"], "packageManager": "yarn@4.5.0" }""");
        File.WriteAllText(Path.Combine(root, "yarn.lock"), string.Empty);
        File.WriteAllText(Path.Combine(root, ".yarnrc.yml"), "nodeLinker: pnp\nnpmAuthToken: ${NPM_TOKEN}\n");
        File.WriteAllText(Path.Combine(root, ".pnp.cjs"), string.Empty);
        Directory.CreateDirectory(Path.Combine(root, ".yarn"));
        File.WriteAllText(Path.Combine(root, ".yarn", "placeholder.txt"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var npmToken = builder.AddParameter("npm-token", "secret-token", secret: true);
        var webApp = builder.AddYarnWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .PublishAsDockerFile(c => c.WithBuildSecret("NPM_TOKEN", npmToken));

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        await Verify(dockerfile);
    }

    [Fact]
    public void AddYarnWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddYarnWorkspace("yarn", "yarn-workspace");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var resource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());

        Assert.NotNull(resource);
        Assert.Equal("yarn", resource.Name);
        Assert.Equal(Path.Combine(builder.AppHostDirectory, "yarn-workspace"), resource.WorkingDirectory);
    }

    [Fact]
    public void AddPnpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddPnpmWorkspace("pnpm", "pnpm-workspace");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var resource = Assert.Single(appModel.Resources.OfType<PnpmWorkspaceResource>());

        Assert.NotNull(resource);
        Assert.Equal("pnpm", resource.Name);
        Assert.Equal(Path.Combine(builder.AppHostDirectory, "pnpm-workspace"), resource.WorkingDirectory);
    }

    [Fact]
    public void AddNpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddNpmWorkspace("npm", "npm-workspace");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var resource = Assert.Single(appModel.Resources.OfType<NpmWorkspaceResource>());

        Assert.NotNull(resource);
        Assert.Equal("npm", resource.Name);
        Assert.Equal(Path.Combine(builder.AppHostDirectory, "npm-workspace"), resource.WorkingDirectory);
    }

    [Fact]
    public void AddBunWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddBunWorkspace("bun", "bun-workspace");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var resource = Assert.Single(appModel.Resources.OfType<BunWorkspaceResource>());

        Assert.NotNull(resource);
        Assert.Equal("bun", resource.Name);
        Assert.Equal(Path.Combine(builder.AppHostDirectory, "bun-workspace"), resource.WorkingDirectory);
    }

    [Fact]
    public void NpmWorkspaceGetRunScriptCommand()
    {
        var workspace = new NpmWorkspaceResource("test", "/tmp");
        // npm places the workspace selector AFTER the script name (it does not fit the prefix-before-run model).
        Assert.Equal(["npm", "run", "build", "--workspace=my-app"], workspace.GetRunScriptCommand("my-app", "build", []));
    }

    [Fact]
    public void BunWorkspaceGetRunScriptCommand()
    {
        var workspace = new BunWorkspaceResource("test", "/tmp");
        // bun requires the attached "--filter=<name>" form; the space-separated form fails to match
        // the member once "run" follows (observed on bun 1.3.14).
        Assert.Equal(["bun", "--filter=my-app", "run", "build"], workspace.GetRunScriptCommand("my-app", "build", []));
    }

    [Fact]
    public void AddJavaScriptAppToNpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddNpmWorkspace("npm", "npm-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<NpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.Equal("app1", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);

        Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        Assert.Same(workspaceResource, wsCtx.Workspace);
        Assert.Equal("project1", wsCtx.WorkspaceProjectName);

        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");

        // Verify the full npm workspace argv: selector trails the script (no `--` since dev takes no args).
        Assert.True(appResource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsCallbackAnnotations));
        List<object> args = [];
        var ctx = new CommandLineArgsCallbackContext(args, appResource);

        foreach (var annotation in argsCallbackAnnotations)
        {
            annotation.Callback(ctx);
        }

        Assert.Collection(args,
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("dev", arg),
            arg => Assert.Equal("--workspace=project1", arg)
        );
    }

    [Fact]
    public void AddJavaScriptAppToBunWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddBunWorkspace("bun", "bun-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<BunWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.Equal("app1", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);

        Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        Assert.Same(workspaceResource, wsCtx.Workspace);
        Assert.Equal("project1", wsCtx.WorkspaceProjectName);

        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");

        Assert.True(appResource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsCallbackAnnotations));
        List<object> args = [];
        var ctx = new CommandLineArgsCallbackContext(args, appResource);

        foreach (var annotation in argsCallbackAnnotations)
        {
            annotation.Callback(ctx);
        }

        Assert.Collection(args,
            arg => Assert.Equal("--filter=project1", arg),
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("dev", arg)
        );
    }

    [Fact]
    public void AddViteAppToNpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddNpmWorkspace("npm", "npm-workspace");
        workspace.AddViteApp("web", "project1", "packages/web");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<NpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<ViteAppResource>());

        Assert.Equal("web", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");
    }

    [Fact]
    public void AddNodeAppToBunWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddBunWorkspace("bun", "bun-workspace");
        workspace.AddNodeApp("api", "project1", "server.js", "apps/api");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<BunWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<NodeAppResource>());

        Assert.Equal("api", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/api");
    }

    [Fact]
    public void AddBunAppToBunWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddBunWorkspace("bun", "bun-workspace");
        workspace.AddBunApp("api", "project1", "server.ts", "apps/api");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<BunWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<BunAppResource>());

        Assert.Equal("api", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/api");
    }

    [Fact]
    public void AddWorkspaceAppWithoutPackagePathDerivesItFromProjectName()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);

        // The member "api" lives under packages/api on disk; omitting packagePath should resolve to
        // that directory via workspace discovery (matching the package.json "name").
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api" }""");

        var builder = DistributedApplication.CreateBuilder();
        var workspace = builder.AddNpmWorkspace("ws", root);
        workspace.AddJavaScriptApp("apiApp", "api");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<NpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        AssertWorkspaceAppWiring(appResource, workspaceResource, "api", "packages/api");
    }

    [Fact]
    public void AddWorkspaceAppWithUnknownProjectNameAndNoPackagePathThrows()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");

        var apiDir = Path.Combine(root, "packages", "api");
        Directory.CreateDirectory(apiDir);
        File.WriteAllText(Path.Combine(apiDir, "package.json"), """{ "name": "api" }""");

        var builder = DistributedApplication.CreateBuilder();
        var workspace = builder.AddNpmWorkspace("ws", root);

        var ex = Assert.Throws<InvalidOperationException>(() => workspace.AddJavaScriptApp("ghost", "does-not-exist"));
        Assert.Contains("does-not-exist", ex.Message);
    }

    [Fact]
    public void AddJavaScriptAppToYarnWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.Equal("app1", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);

        // Verify workspace context annotation is present
        Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        Assert.Same(workspaceResource, wsCtx.Workspace);
        Assert.Equal("project1", wsCtx.WorkspaceProjectName);

        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");

        // Verify the arguments are the full workspace argv (the resource owns the whole command).
        Assert.True(appResource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsCallbackAnnotations));
        List<object> args = [];
        var ctx = new CommandLineArgsCallbackContext(args, appResource);

        foreach (var annotation in argsCallbackAnnotations)
        {
            annotation.Callback(ctx);
        }

        Assert.Collection(args,
            arg => Assert.Equal("workspace", arg),
            arg => Assert.Equal("project1", arg),
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("dev", arg)
        );
    }

    [Fact]
    public void AddJavaScriptAppToPnpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddPnpmWorkspace("pnpm", "pnpm-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<PnpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        Assert.Equal("app1", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);

        // Verify workspace context annotation
        Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        Assert.Equal("project1", wsCtx.WorkspaceProjectName);

        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");

        // Verify the run-mode argv scopes to the single member. A topological filter suffix must NOT
        // appear here: it would make pnpm run `dev` in every workspace dependency and forward the dev
        // args to all of them. Dependency building is a separate publish-only command (GetBuildDependenciesCommand).
        Assert.True(appResource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsCallbackAnnotations));
        List<object> args = [];
        var ctx = new CommandLineArgsCallbackContext(args, appResource);

        foreach (var annotation in argsCallbackAnnotations)
        {
            annotation.Callback(ctx);
        }

        Assert.Collection(args,
            arg => Assert.Equal("--filter", arg),
            arg => Assert.Equal("project1", arg),
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("dev", arg)
        );
    }

    [Theory]
    [InlineData("vite", "--port")]
    [InlineData("next", "-p")]
    public async Task NpmWorkspaceFrameworkAppWithScriptArgsEmitsSingleSeparator(string framework, string portFlag)
    {
        // Regression: the npm workspace run command already adds "--" before custom script args, and the
        // Vite/Next args callback added a second one before the port flag. npm forwards the second "--"
        // to the framework CLI, which then stops parsing options and ignores the allocated port.
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create().WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        File.WriteAllText(Path.Combine(root, "package-lock.json"), string.Empty);
        CreateWorkspaceMember(root, "web", $$"""{ "name": "web", "scripts": { "dev": "{{framework}} dev" } }""");

        var workspace = builder.AddNpmWorkspace("ws", root);
        IResourceBuilder<JavaScriptAppResource> app = framework == "vite"
            ? workspace.AddViteApp("web", "web", "packages/web").WithRunScript("dev", ["--host"])
            : workspace.AddNextJsApp("web", "web", "packages/web").WithRunScript("dev", ["--turbo"]);

        // Invoke the args callback directly instead of resolving the argument list: the port value is an
        // endpoint reference that would wait for allocation, which never happens without starting the app.
        // The first callback is the one that composes the run command (WithDebugSupport adds more).
        var commandLineArgsAnnotation = app.Resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>().First();
        var args = new List<object>();
        await commandLineArgsAnnotation.Callback(new CommandLineArgsCallbackContext(args, app.Resource));

        Assert.Collection(args,
            arg => Assert.Equal("run", arg),
            arg => Assert.Equal("dev", arg),
            arg => Assert.Equal("--workspace=web", arg),
            arg => Assert.Equal("--", arg),
            arg => Assert.Equal(framework == "vite" ? "--host" : "--turbo", arg),
            arg => Assert.Equal(portFlag, arg),
            arg => { }); // port value is dynamic
    }

    [Theory]
    [InlineData("npm")]
    [InlineData("yarn")]
    [InlineData("pnpm")]
    [InlineData("bun")]
    public async Task WorkspaceAppRunCommandDoesNotRepeatExecutableInArgs(string packageManager)
    {
        // Regression: GetRunScriptCommand returns the full argv including the executable. Run mode used to
        // set the package manager as the resource command AND emit the full argv as args, launching
        // e.g. `pnpm pnpm --filter web run dev`. The executable must appear exactly once, as the command.
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create().WithResourceCleanUp(true);

        // The before-start hooks run the workspace validator, so the workspace must exist on disk with
        // its member declaration and the package manager's lockfile.
        var root = Path.Combine(tempDir.Path, "ws");
        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "dev": "vite" } }""");

        if (packageManager == "pnpm")
        {
            File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
            File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        }
        else
        {
            File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root", "workspaces": ["packages/*"] }""");
        }

        var lockfile = packageManager switch
        {
            "npm" => "package-lock.json",
            "yarn" => "yarn.lock",
            "pnpm" => "pnpm-lock.yaml",
            "bun" => "bun.lock",
            _ => throw new ArgumentOutOfRangeException(nameof(packageManager))
        };
        File.WriteAllText(Path.Combine(root, lockfile), string.Empty);

        IResourceBuilder<JavaScriptAppResource> app = packageManager switch
        {
            "npm" => builder.AddNpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web"),
            "yarn" => builder.AddYarnWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web"),
            "pnpm" => builder.AddPnpmWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web"),
            "bun" => builder.AddBunWorkspace("ws", root).AddJavaScriptApp("web", "web", "packages/web"),
            _ => throw new ArgumentOutOfRangeException(nameof(packageManager))
        };

        using var distributedApp = builder.Build();
        await ExecuteBeforeStartHooksAsync(distributedApp, CancellationToken.None);

        Assert.True(app.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        var expectedArgv = wsCtx.Workspace.GetRunScriptCommand("web", "dev", []);

        var args = await ArgumentEvaluator.GetArgumentListAsync(app.Resource);

        Assert.Equal(packageManager, app.Resource.Command);
        Assert.Equal(expectedArgv[0], app.Resource.Command);
        Assert.Equal(expectedArgv.Skip(1), args);
    }

    [Fact]
    public void WorkspaceAppWaitsForWorkspaceInstaller()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<JavaScriptAppResource>());

        // Verify the installer resource exists for the workspace
        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("yarn-installer", installerResource.Name);

        // Verify the app resource waits for the installer
        Assert.True(appResource.TryGetAnnotationsOfType<WaitAnnotation>(out var waitAnnotations));
        var waitAnnotation = Assert.Single(waitAnnotations);
        Assert.Same(installerResource, waitAnnotation.Resource);
    }

    [Fact]
    public void WorkspaceAppDoesNotCreatePerAppInstaller()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddJavaScriptApp("app1", "project1", "packages/web");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Only the workspace-level installer should exist, not a per-app installer
        var installers = appModel.Resources.OfType<JavaScriptInstallerResource>().ToList();
        Assert.Single(installers);
        Assert.Equal("yarn-installer", installers[0].Name);
    }

    [Fact]
    public void WorkspaceInstallerHasHiddenOnCompletionAnnotation()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddYarnWorkspace("yarn", "yarn-workspace");

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var installerResource = Assert.Single(appModel.Resources.OfType<JavaScriptInstallerResource>());
        Assert.Equal("yarn-installer", installerResource.Name);

        Assert.True(installerResource.TryGetLastAnnotation<HiddenAnnotation>(out var hiddenAnnotation));
        Assert.Equal(HiddenBehavior.OnCompletion, hiddenAnnotation.Behavior);
        Assert.Contains(0, hiddenAnnotation.SuccessfulExitCodes);
    }

    [Fact]
    public void YarnWorkspaceGetRunScriptCommandReturnsFullArgv()
    {
        var workspace = new YarnWorkspaceResource("test", "/tmp");
        Assert.Equal(["yarn", "workspace", "my-app", "run", "build"], workspace.GetRunScriptCommand("my-app", "build", []));
    }

    [Fact]
    public void PnpmWorkspaceGetRunScriptCommandScopesToSingleMember()
    {
        var workspace = new PnpmWorkspaceResource("test", "/tmp");
        // The script command must never carry the topological "..." suffix: it would run the script
        // in every workspace dependency and forward the script args to all of them. Dependency
        // building is a separate, args-free command (see GetBuildDependenciesCommand tests).
        Assert.Equal(["pnpm", "--filter", "my-app", "run", "build"], workspace.GetRunScriptCommand("my-app", "build", []));
    }

    [Fact]
    public void PnpmWorkspaceGetBuildDependenciesCommandUsesDependenciesOnlyFilter()
    {
        var workspace = new PnpmWorkspaceResource("test", "/tmp");
        // "<name>^..." selects the member's workspace dependencies excluding the member itself,
        // in topological order, so libraries build before the member without receiving its args.
        // "--if-present" skips dependencies that don't define the build script instead of failing.
        Assert.Equal(["pnpm", "--config.sync-injected-deps-after-scripts=build", "--filter", "my-app^...", "run", "--if-present", "build"], workspace.GetBuildDependenciesCommand("my-app", "build"));
    }

    [Fact]
    public void GetBuildDependenciesCommandReturnsNullWhenPackageManagerHasNoTopologicalSelector()
    {
        // npm/yarn/bun have no native dependencies-first selector, so they opt out of the
        // dependency pre-build step entirely instead of taking a flag they would ignore.
        Assert.Null(new NpmWorkspaceResource("test", "/tmp").GetBuildDependenciesCommand("my-app", "build"));
        Assert.Null(new YarnWorkspaceResource("test", "/tmp").GetBuildDependenciesCommand("my-app", "build"));
        Assert.Null(new BunWorkspaceResource("test", "/tmp").GetBuildDependenciesCommand("my-app", "build"));
    }

    [Fact]
    public void PnpmWorkspaceGetDeployCommandPrunesMemberToTargetDirectory()
    {
        var workspace = new PnpmWorkspaceResource("test", "/tmp");
        Assert.Equal(["pnpm", "--filter", "my-app", "deploy", "--prod", "/deploy"], workspace.GetDeployCommand("my-app", "/deploy"));
    }

    [Fact]
    public void GetDeployCommandReturnsNullWhenPackageManagerHasNoSelfContainedDeploy()
    {
        // Only pnpm has a self-contained "deploy" command. npm/yarn/bun opt out (null) so the
        // PackageScript generator falls back to the prod-deps overlay shape for them.
        Assert.Null(new NpmWorkspaceResource("test", "/tmp").GetDeployCommand("my-app", "/deploy"));
        Assert.Null(new YarnWorkspaceResource("test", "/tmp").GetDeployCommand("my-app", "/deploy"));
        Assert.Null(new BunWorkspaceResource("test", "/tmp").GetDeployCommand("my-app", "/deploy"));
    }

    [Fact]
    public void AddViteAppToYarnWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddViteApp("web", "project1", "packages/web");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<ViteAppResource>());

        Assert.Equal("web", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");
    }

    [Fact]
    public void AddViteAppToPnpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddPnpmWorkspace("pnpm", "pnpm-workspace");
        workspace.AddViteApp("web", "project1", "packages/web");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<PnpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<ViteAppResource>());

        Assert.Equal("web", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "packages/web");
    }

    [Fact]
    public void AddNextJsAppToYarnWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddNextJsApp("web", "project1", "apps/web");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<NextJsAppResource>());

        Assert.Equal("web", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/web");
    }

    [Fact]
    public void AddNextJsAppToPnpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddPnpmWorkspace("pnpm", "pnpm-workspace");
        workspace.AddNextJsApp("web", "project1", "apps/web");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<PnpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<NextJsAppResource>());

        Assert.Equal("web", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/web");
    }

    [Fact]
    public void AddNodeAppToYarnWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddYarnWorkspace("yarn", "yarn-workspace");
        workspace.AddNodeApp("api", "project1", "server.js", "apps/api");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<YarnWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<NodeAppResource>());

        Assert.Equal("api", appResource.Name);
        Assert.Equal(workspaceResource.WorkingDirectory, appResource.WorkingDirectory);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/api");
    }

    [Fact]
    public void AddNodeAppToPnpmWorkspaceCreatesResource()
    {
        var builder = DistributedApplication.CreateBuilder();

        var workspace = builder.AddPnpmWorkspace("pnpm", "pnpm-workspace");
        workspace.AddNodeApp("api", "project1", "server.js", "apps/api");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var workspaceResource = Assert.Single(appModel.Resources.OfType<PnpmWorkspaceResource>());
        var appResource = Assert.Single(appModel.Resources.OfType<NodeAppResource>());

        Assert.Equal("api", appResource.Name);
        AssertWorkspaceAppWiring(appResource, workspaceResource, "project1", "apps/api");
    }

    [Fact]
    public async Task WorkspaceStaticWebsiteContainerFilesSourceMatchesDockerfileCopyFrom()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .PublishAsStaticWebsite();

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        // The container-files source must be the member-scoped build output so a consuming
        // resource copies from the same path the runtime stage copies from in the Dockerfile.
        var containerFilesSource = webApp.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>().Single();
        Assert.Equal("/app/packages/web/dist", containerFilesSource.SourcePath);
        Assert.Contains($"COPY --from=build {containerFilesSource.SourcePath} /app/wwwroot", dockerfile);
    }

    [Fact]
    public async Task WorkspaceNodeServerContainerFilesSourceMatchesDockerfileCopyFrom()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .PublishAsNodeServer("dist/server/index.mjs", "dist");

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var dockerfile = await File.ReadAllTextAsync(Path.Combine(tempDir.Path, "web.Dockerfile"));

        var containerFilesSource = webApp.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>().Single();
        Assert.Equal("/app/packages/web/dist", containerFilesSource.SourcePath);
        Assert.Contains($"COPY --from=build {containerFilesSource.SourcePath} {containerFilesSource.SourcePath}", dockerfile);
    }

    [Fact]
    public async Task ContainerFilesSourceResolvesWorkspacePathRegardlessOfConfigOrder()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "root" }""");
        File.WriteAllText(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        File.WriteAllText(Path.Combine(root, "pnpm-lock.yaml"), string.Empty);

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """{ "name": "web", "scripts": { "build": "vite build" } }""");

        var workspace = builder.AddPnpmWorkspace("ws", root);
        var webApp = workspace.AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build")
            .PublishAsStaticWebsite();

        // Simulate the workspace-app-path annotation being established AFTER PublishAs* by
        // re-applying it last. Because the container-files source is resolved lazily at
        // Dockerfile-generation time, the resolved SourcePath must still be member-scoped
        // regardless of the order in which workspace config and PublishAs* ran.
        webApp.WithAnnotation(new JavaScriptWorkspaceAppPathAnnotation(webDir, "packages/web"));

        await ManifestUtils.GetManifest(webApp.Resource, tempDir.Path);

        var containerFilesSource = webApp.Resource.Annotations.OfType<ContainerFilesSourceAnnotation>().Single();
        Assert.Equal("/app/packages/web/dist", containerFilesSource.SourcePath);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyPnpmWorkspaceMemberDockerImageBuilds()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A real two-member pnpm workspace where `web` depends on the workspace library `shared`
        // (workspace:*). The generated Dockerfile first builds web's workspace dependencies with
        // `pnpm --filter web^... run --if-present build` (dependencies only, no build args), then the
        // member itself with `pnpm --filter web run build`, so `shared` is built before `web`. Note that
        // this test only asserts the image builds. Build scripts avoid network installs so the image
        // build is deterministic in CI while still validating the generated Dockerfile end-to-end.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true }""");
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-workspace.yaml"), "packages:\n  - \"packages/*\"\n");
        // A real pnpm v9 lockfile that matches the two members below (web -> shared via workspace:*).
        // The validator requires a recognized lockfile, and the in-container `pnpm install --frozen-lockfile`
        // requires the importers' specifiers to match the member package.json files exactly. This lockfile
        // was generated by `pnpm install --lockfile-only` for this exact fixture shape (only the internal
        // workspace:* link, no registry dependencies, so the install needs no network).
        await File.WriteAllTextAsync(Path.Combine(root, "pnpm-lock.yaml"), """
            lockfileVersion: '9.0'

            settings:
              autoInstallPeers: true
              excludeLinksFromLockfile: false

            importers:

              .: {}

              packages/shared: {}

              packages/web:
                dependencies:
                  shared:
                    specifier: workspace:*
                    version: link:../shared

            """);

        var sharedDir = Path.Combine(root, "packages", "shared");
        Directory.CreateDirectory(sharedDir);
        await File.WriteAllTextAsync(Path.Combine(sharedDir, "package.json"), """{ "name": "shared", "version": "1.0.0", "scripts": { "build": "echo shared-built" } }""");

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """{ "name": "web", "version": "1.0.0", "dependencies": { "shared": "workspace:*" }, "scripts": { "build": "echo web-built" } }""");

        var webApp = builder.AddPnpmWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build");

        var imageId = await GenerateDockerfileAndBuildImageAsync(webApp.Resource, root, "web", TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(imageId), "docker build should produce an image id");
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyYarnPnPWorkspaceMemberDockerImageBuilds()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A Yarn Berry / PnP workspace (nodeLinker: pnp, .yarnrc.yml + .yarn dir + .pnp.cjs). The presence
        // of .pnp.cjs flips WithYarnWorkspaceDefaults into PnP mode, so the generated Dockerfile re-runs
        // `yarn install` after `COPY . .` to regenerate .pnp.cjs (which embeds absolute paths) with the
        // container's paths. The members declare only the workspace:* internal link (no registry deps),
        // so `yarn install --immutable` resolves offline against the matching lockfile below.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "workspaces": ["packages/*"], "packageManager": "yarn@4.5.0" }""");
        await File.WriteAllTextAsync(Path.Combine(root, ".yarnrc.yml"), "nodeLinker: pnp\nenableTelemetry: false\n");
        Directory.CreateDirectory(Path.Combine(root, ".yarn"));
        await File.WriteAllTextAsync(Path.Combine(root, ".yarn", ".gitkeep"), string.Empty);
        // A placeholder .pnp.cjs is enough to trigger PnP detection on the host; the container's
        // post-copy `yarn install` regenerates the real one for the build to run against.
        await File.WriteAllTextAsync(Path.Combine(root, ".pnp.cjs"), "// placeholder regenerated by yarn install in the container\n");

        // Matching yarn 4 lockfile (generated by `yarn install` for this fixture shape) so the
        // first --immutable install does not fail on lockfile drift.
        await File.WriteAllTextAsync(Path.Combine(root, "yarn.lock"), """
            # This file is generated by running "yarn install" inside your project.
            # Manual changes might be lost - proceed with caution!

            __metadata:
              version: 8
              cacheKey: 10c0

            "root@workspace:.":
              version: 0.0.0-use.local
              resolution: "root@workspace:."
              languageName: unknown
              linkType: soft

            "shared@workspace:*, shared@workspace:packages/shared":
              version: 0.0.0-use.local
              resolution: "shared@workspace:packages/shared"
              languageName: unknown
              linkType: soft

            "web@workspace:packages/web":
              version: 0.0.0-use.local
              resolution: "web@workspace:packages/web"
              dependencies:
                shared: "workspace:*"
              languageName: unknown
              linkType: soft

            """);

        var sharedDir = Path.Combine(root, "packages", "shared");
        Directory.CreateDirectory(sharedDir);
        await File.WriteAllTextAsync(Path.Combine(sharedDir, "package.json"), """{ "name": "shared", "version": "1.0.0", "scripts": { "build": "echo shared-built" } }""");

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """{ "name": "web", "version": "1.0.0", "dependencies": { "shared": "workspace:*" }, "scripts": { "build": "echo web-built" } }""");

        var webApp = builder.AddYarnWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build");

        var imageId = await GenerateDockerfileAndBuildImageAsync(webApp.Resource, root, "web", TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(imageId), "docker build should produce an image id");
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyNpmWorkspaceMemberDockerImageBuilds()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A real two-member npm workspace where `web` depends on the workspace library `shared`.
        // The T3 validator requires a recognized lockfile, and publish mode installs with `npm ci`,
        // which requires a package-lock.json consistent with the tree. The members declare only the
        // internal workspace link (no registry dependencies), so `npm ci` resolves entirely offline.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "workspaces": ["packages/*"] }""");
        // A real npm lockfileVersion 3 package-lock.json for this exact fixture (web -> shared via the
        // internal workspace link only). Generated by `npm install --package-lock-only` in a node:22-slim
        // container for this shape; verified that `npm ci` then `npm run build --workspace=web` runs with
        // --network=none (no registry access), so the in-container install is deterministic and offline.
        await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), """
            {
              "name": "root",
              "lockfileVersion": 3,
              "requires": true,
              "packages": {
                "": {
                  "name": "root",
                  "workspaces": [
                    "packages/*"
                  ]
                },
                "node_modules/shared": {
                  "resolved": "packages/shared",
                  "link": true
                },
                "node_modules/web": {
                  "resolved": "packages/web",
                  "link": true
                },
                "packages/shared": {
                  "version": "1.0.0"
                },
                "packages/web": {
                  "version": "1.0.0",
                  "dependencies": {
                    "shared": "*"
                  }
                }
              }
            }
            """);

        var sharedDir = Path.Combine(root, "packages", "shared");
        Directory.CreateDirectory(sharedDir);
        await File.WriteAllTextAsync(Path.Combine(sharedDir, "package.json"), """{ "name": "shared", "version": "1.0.0", "scripts": { "build": "echo shared-built" } }""");

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """{ "name": "web", "version": "1.0.0", "dependencies": { "shared": "*" }, "scripts": { "build": "echo web-built" } }""");

        var webApp = builder.AddNpmWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build");

        var imageId = await GenerateDockerfileAndBuildImageAsync(webApp.Resource, root, "web", TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(imageId), "docker build should produce an image id");
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime | TestFeature.ContainerImageBuild)]
    [OuterloopTest("long-running docker build")]
    public async Task VerifyBunWorkspaceMemberDockerImageBuilds()
    {
        using var tempDir = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputPath: tempDir.Path).WithResourceCleanUp(true);

        // A real two-member bun workspace where `web` depends on the workspace library `shared`
        // (workspace:*). Members use the oven/bun:1 base image, and publish mode installs with
        // `bun install --frozen-lockfile` when a bun.lock is present. The members declare only the
        // internal workspace link (no registry dependencies), so the frozen install resolves offline.
        var root = Path.Combine(tempDir.Path, "ws");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{ "name": "root", "private": true, "workspaces": ["packages/*"] }""");
        // A real bun.lock (text format, lockfileVersion 1) for this exact fixture, generated by
        // `bun install` in an oven/bun:1 container. Verified that `bun install --frozen-lockfile`
        // then `bun --filter=web run build` runs with --network=none, so the install is offline.
        await File.WriteAllTextAsync(Path.Combine(root, "bun.lock"), """
            {
              "lockfileVersion": 1,
              "configVersion": 1,
              "workspaces": {
                "": {
                  "name": "root",
                },
                "packages/shared": {
                  "name": "shared",
                  "version": "1.0.0",
                },
                "packages/web": {
                  "name": "web",
                  "version": "1.0.0",
                  "dependencies": {
                    "shared": "workspace:*",
                  },
                },
              },
              "packages": {
                "shared": ["shared@workspace:packages/shared"],

                "web": ["web@workspace:packages/web"],
              }
            }
            """);

        var sharedDir = Path.Combine(root, "packages", "shared");
        Directory.CreateDirectory(sharedDir);
        await File.WriteAllTextAsync(Path.Combine(sharedDir, "package.json"), """{ "name": "shared", "version": "1.0.0", "scripts": { "build": "echo shared-built" } }""");

        var webDir = Path.Combine(root, "packages", "web");
        Directory.CreateDirectory(webDir);
        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """{ "name": "web", "version": "1.0.0", "dependencies": { "shared": "workspace:*" }, "scripts": { "build": "echo web-built" } }""");

        var webApp = builder.AddBunWorkspace("ws", root)
            .AddJavaScriptApp("web", "web", "packages/web")
            .WithBuildScript("build");

        var imageId = await GenerateDockerfileAndBuildImageAsync(webApp.Resource, root, "web", TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(imageId), "docker build should produce an image id");
    }

    /// <summary>
    /// Materializes the publish-mode Dockerfile generated for a workspace member into its build
    /// context (the workspace root) and runs a real <c>docker build</c>, returning the built image id.
    /// </summary>
    private static async Task<string> GenerateDockerfileAndBuildImageAsync(
        IResource resource,
        string contextPath,
        string dockerfileName,
        CancellationToken cancellationToken,
        Func<string, Task>? verifyImageAsync = null)
    {
        // Build the model so the deferred PublishAsDockerFile callback attaches the
        // DockerfileBuildAnnotation (which carries the factory + build context path).
        await ManifestUtils.GetManifest(resource, contextPath);

        Assert.True(resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuild));

        // Emit the generated Dockerfile (and its .dockerignore sibling) into the workspace-root
        // context so `docker build <context>` sees the same relative COPY paths the Dockerfile uses.
        var dockerfilePath = Path.Combine(contextPath, $"{dockerfileName}.Dockerfile");
        var factoryContext = new DockerfileFactoryContext
        {
            Services = new ServiceCollection().BuildServiceProvider(),
            Resource = resource,
            CancellationToken = cancellationToken
        };
        await dockerfileBuild.EmitDockerfileArtifactsAsync(factoryContext, dockerfilePath);

        Assert.True(File.Exists(dockerfilePath), $"Dockerfile should exist at {dockerfilePath}");

        var imageName = $"aspire-ws-test-{Guid.NewGuid():N}";
        try
        {
            // Forward the annotation's build secrets the same way the container runtimes do
            // (ContainerRuntimeBase.BuildSecrets): a FileInfo value becomes a type=file secret and a parameter a
            // type=env secret. Going through
            // the annotation keeps the test honest about the plumbing rather than hardcoding the secret here.
            var secretArgs = new StringBuilder();
            var secretEnvironment = new Dictionary<string, string>();
            foreach (var (id, value) in dockerfileBuild.BuildSecrets)
            {
                switch (value)
                {
                    case FileInfo file:
                        secretArgs.Append(CultureInfo.InvariantCulture, $" --secret id={id},type=file,src=\"{file.FullName}\"");
                        break;
                    case ParameterResource parameter:
                        // A parameter becomes a type=env secret read from the build process environment under
                        // the upper-cased id, as ContainerRuntimeBase.BuildSecrets emits it.
                        var environmentName = id.ToUpperInvariant();
                        secretArgs.Append(CultureInfo.InvariantCulture, $" --secret id={id},type=env,env={environmentName}");
                        secretEnvironment[environmentName] = await parameter.GetValueAsync(cancellationToken) ?? string.Empty;
                        break;
                    default:
                        throw new NotSupportedException($"Build secret '{id}' of type {value.GetType()} is not supported by this test helper.");
                }
            }

            var buildResult = await RunDockerCommandAsync(
                $"build --network=host{secretArgs} -t {imageName} -f \"{dockerfilePath}\" .",
                contextPath,
                cancellationToken,
                secretEnvironment);

            Assert.True(buildResult.ExitCode == 0, $"Docker build failed with exit code {buildResult.ExitCode}.\nStdout: {buildResult.Stdout}\nStderr: {buildResult.Stderr}");

            var inspect = await RunDockerCommandAsync($"image inspect -f \"{{{{.Id}}}}\" {imageName}", contextPath, cancellationToken);
            Assert.True(inspect.ExitCode == 0, $"docker image inspect failed: {inspect.Stderr}");

            // Inspect the image before the finally block removes it.
            if (verifyImageAsync is not null)
            {
                await verifyImageAsync(imageName);
            }

            return inspect.Stdout.Trim();
        }
        finally
        {
            await RunDockerCommandAsync($"rmi -f {imageName}", contextPath, cancellationToken);
        }
    }

    /// <summary>
    /// Runs <paramref name="shellCommand"/> with <c>sh -c</c> in a throwaway container of <paramref name="imageName"/>,
    /// overriding the entrypoint so the image's own command is not started, and returns its stdout.
    /// </summary>
    private static async Task<string> RunInImageAsync(string imageName, string shellCommand, string workingDirectory, CancellationToken cancellationToken)
    {
        var result = await RunDockerCommandAsync(
            $"run --rm --entrypoint sh {imageName} -c \"{shellCommand.Replace("\"", "\\\"")}\"",
            workingDirectory,
            cancellationToken);

        Assert.True(result.ExitCode == 0, $"Command '{shellCommand}' failed in image {imageName} with exit code {result.ExitCode}.\nStdout: {result.Stdout}\nStderr: {result.Stderr}");
        return result.Stdout;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDockerCommandAsync(
        string arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = "docker",
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            processStartInfo.Environment[name] = value;
        }

        using var process = Process.Start(processStartInfo);
        Assert.NotNull(process);

        // Read both streams concurrently to avoid deadlock when a pipe buffer fills.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void CreateWorkspaceMember(string root, string directoryName, string packageJson)
    {
        var memberDir = Path.Combine(root, "packages", directoryName);
        Directory.CreateDirectory(memberDir);
        File.WriteAllText(Path.Combine(memberDir, "package.json"), packageJson);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    private static void AssertWorkspaceAppWiring(
        JavaScriptAppResource appResource,
        JavaScriptWorkspaceResource workspaceResource,
        string workspaceProjectName,
        string? expectedPackagePath = null)
    {
        // Workspace context annotation present and points at the right workspace/project
        Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx));
        Assert.Same(workspaceResource, wsCtx.Workspace);
        Assert.Equal(workspaceProjectName, wsCtx.WorkspaceProjectName);

        // Package manager and install command inherited from workspace
        Assert.True(appResource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out _));
        Assert.True(appResource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out _));

        // Parent relationship points at the workspace
        Assert.True(appResource.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var relationships));
        Assert.Contains(relationships, r => r.Type == "Parent" && ReferenceEquals(r.Resource, workspaceResource));

        if (expectedPackagePath is not null)
        {
            Assert.True(appResource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var workspaceAppPath));
            Assert.Equal(expectedPackagePath, workspaceAppPath.PackagePath);

            var expectedAppDirectory = Path.Combine(
                [workspaceResource.WorkingDirectory, .. expectedPackagePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)]);

            Assert.Equal(expectedAppDirectory, workspaceAppPath.AppDirectory);
        }

        // Installer wait wired up
        Assert.True(appResource.TryGetAnnotationsOfType<WaitAnnotation>(out var waits));
        Assert.Contains(waits, w => w.Resource is JavaScriptInstallerResource);
    }
}
