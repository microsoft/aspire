// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIREPROJECTS001
#pragma warning disable ASPIRECOMPUTE003

using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Publishing;

[SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "WSLc is Windows-only.")]
public class WslcContainerRuntimeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task CheckIfRunningAsync_UsesContainerList(int exitCode, bool expected)
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(exitCode);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        Assert.Equal(expected, await runtime.CheckIfRunningAsync(TestContext.Current.CancellationToken));
        Assert.Equal("container ls -n 1", Assert.Single(runner.ProcessSpecs).Arguments);
    }

    [Fact]
    public async Task BuildImageAsync_PassesBuildArgumentsSecretsAndStage()
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        var unsetVariable = $"ASPIRE_WSLC_BUILD_ARG_{Guid.NewGuid():N}";

        await runtime.BuildImageAsync(
            "context",
            "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", Tag = "latest", ImageFormat = ContainerImageFormat.Docker },
            new() { ["VERSION"] = "1.0", [unsetVariable] = null },
            new()
            {
                ["token"] = new("secret-value", BuildImageSecretType.Environment),
                ["file"] = new("secret.txt", BuildImageSecretType.File)
            },
            "final",
            TestContext.Current.CancellationToken);

        var spec = Assert.Single(runner.ProcessSpecs);
        Assert.Equal("wslc", spec.ExecutablePath);
        Assert.Equal(
            ["build", "--file", "Dockerfile", "--tag", "myapp:latest", "--build-arg", "VERSION=1.0",
                "--secret", "id=token,type=env,env=TOKEN", "--secret", "id=file,type=file,src=secret.txt", "--target", "final",
                Path.GetFullPath("context")],
            spec.ArgumentList);
        Assert.Equal("secret-value", spec.EnvironmentVariables["TOKEN"]);
        Assert.Equal(1, Assert.Single(runner.Disposables).DisposeCallCount);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("host-value", null, "host-value")]
    [InlineData("", null, "")]
    [InlineData("""say "hello world" C:\path with spaces\trailing\ a=b""", null, """say "hello world" C:\path with spaces\trailing\ a=b""")]
    [InlineData("host-value", "explicit-value", "explicit-value")]
    [InlineData("host-value", "", "")]
    [InlineData(null, "", "")]
    public async Task BuildImageAsync_ResolvesInheritedBuildArguments(string? hostValue, string? explicitValue, string? expectedValue)
    {
        var variable = $"ASPIRE_WSLC_BUILD_ARG_{Guid.NewGuid():N}";
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        try
        {
            Environment.SetEnvironmentVariable(variable, hostValue);
            Assert.Equal(hostValue, Environment.GetEnvironmentVariable(variable));
            var buildArguments = new Dictionary<string, string?> { [variable] = explicitValue };

            await runtime.BuildImageAsync(
                "context", "Dockerfile", new ContainerImageBuildOptions { ImageName = "myapp" },
                buildArguments, [], null, TestContext.Current.CancellationToken);

            var expected = new List<string> { "build", "--file", "Dockerfile", "--tag", "myapp" };
            if (expectedValue is not null)
            {
                expected.AddRange(["--build-arg", $"{variable}={expectedValue}"]);
            }
            expected.Add(Path.GetFullPath("context"));
            var spec = Assert.Single(runner.ProcessSpecs);
            Assert.Null(spec.Arguments);
            Assert.Equal(expected, spec.ArgumentList);
            Assert.Equal(explicitValue, buildArguments[variable]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(ContainerTargetPlatform.LinuxAmd64, Architecture.Arm64)]
    [InlineData(ContainerTargetPlatform.LinuxArm64, Architecture.X64)]
    [InlineData(ContainerTargetPlatform.LinuxArm64, Architecture.Arm64)]
    [InlineData(ContainerTargetPlatform.AllLinux, Architecture.X64)]
    [InlineData(ContainerTargetPlatform.WindowsAmd64, Architecture.X64)]
    public async Task BuildImageAsync_RejectsPlatformOtherThanHostAmd64BeforeStartingProcess(ContainerTargetPlatform platform, Architecture hostArchitecture)
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner) { HostArchitecture = hostArchitecture };

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", TargetPlatform = platform },
            [], [], null, TestContext.Current.CancellationToken));

        Assert.StartsWith(
            $"WSLc cannot build Dockerfile images for '{platform.ToRuntimePlatformString()}' on this {hostArchitecture.ToString().ToLowerInvariant()} host.",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Empty(runner.ProcessSpecs);
    }

    [Fact]
    public async Task BuildImageAsync_LinuxAmd64OnX64Host_BuildsWithoutPlatformSwitch()
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner) { HostArchitecture = Architecture.X64 };

        await runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", TargetPlatform = ContainerTargetPlatform.LinuxAmd64 },
            [], [], null, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["build", "--file", "Dockerfile", "--tag", "myapp", Path.GetFullPath("context")],
            Assert.Single(runner.ProcessSpecs).ArgumentList);
    }

    [Theory]
    [InlineData(ContainerImageFormat.Oci, null, null)]
    [InlineData(ContainerImageFormat.Oci, "", null)]
    [InlineData(null, null, ContainerImageDestination.Archive)]
    public async Task BuildImageAsync_OciOrArchiveWithoutOutputPath_ThrowsBeforeStartingProcess(
        ContainerImageFormat? format, string? outputPath, ContainerImageDestination? destination)
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", ImageFormat = format, OutputPath = outputPath, Destination = destination },
            [], [], null, TestContext.Current.CancellationToken));

        Assert.Equal("options", exception.ParamName);
        Assert.Empty(runner.ProcessSpecs);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(ContainerImageFormat.Docker, null)]
    [InlineData(ContainerImageFormat.Oci, null)]
    [InlineData(ContainerImageFormat.Oci, ContainerImageDestination.Archive)]
    public async Task BuildImageAsync_WithOutputPath_BuildsUnderPrivateTagAndSavesRequestedTag(
        ContainerImageFormat? format, ContainerImageDestination? destination)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = workspace.WorkspaceRoot.FullName;
        var runner = CreateSaveProcessRunner(includeOciLayout: true);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        await runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", Tag = "v1", ImageFormat = format, OutputPath = outputPath, Destination = destination },
            [], [], null, TestContext.Current.CancellationToken);

        // `wslc build` stores the image locally, so the requested myapp:v1 must never be tagged there.
        // The build and save use a private tag, which is removed afterwards.
        var archivePath = ResourceExtensions.GetContainerImageArchivePath(outputPath, "myapp:v1");
        string? privateImage = null;
        Assert.Collection(
            runner.ProcessSpecs,
            build =>
            {
                Assert.Equal("build", build.ArgumentList![0]);
                privateImage = build.ArgumentList[build.ArgumentList.ToList().IndexOf("--tag") + 1];
                Assert.Matches("^myapp:aspire-archive-[0-9a-f]{32}$", privateImage);
            },
            save =>
            {
                // The private image is saved to a staging file beside the archive, never to the archive path.
                Assert.Equal("wslc", save.ExecutablePath);
                var arguments = save.ArgumentList!;
                Assert.Equal(["save", "--output"], arguments.Take(2));
                Assert.Equal(privateImage, arguments[3]);
                Assert.Equal(Path.GetDirectoryName(archivePath), Path.GetDirectoryName(arguments[2]));
                Assert.Matches($"^\\.{Regex.Escape(Path.GetFileName(archivePath))}\\.[0-9a-f]{{32}}\\.save\\.tmp$", Path.GetFileName(arguments[2]));
            },
            remove => Assert.Equal($"rmi \"{privateImage}\"", remove.Arguments));

        Assert.Equal(["myapp:v1"], TestContainerImageArchive.ReadDockerImageReferences(archivePath));
        Assert.Equal([Path.GetFileName(archivePath)], Directory.EnumerateFiles(outputPath).Select(Path.GetFileName));
    }

    [Fact]
    public async Task BuildImageAsync_OciArchiveWithoutOciLayout_ThrowsAndRemovesPrivateImage()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var runner = CreateSaveProcessRunner(includeOciLayout: false);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", Tag = "v1", ImageFormat = ContainerImageFormat.Oci, OutputPath = workspace.WorkspaceRoot.FullName },
            [], [], null, TestContext.Current.CancellationToken));

        Assert.StartsWith("WSLc did not write an OCI image layout when saving 'myapp:aspire-archive-", exception.Message, StringComparison.Ordinal);
        Assert.Collection(
            runner.ProcessSpecs,
            build => Assert.Equal("build", build.ArgumentList![0]),
            save => Assert.Equal("save", save.ArgumentList![0]),
            remove => Assert.StartsWith("rmi \"myapp:aspire-archive-", remove.Arguments, StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.WorkspaceRoot.FullName));
    }

    [Fact]
    public async Task BuildImageAsync_WhenArchiveBuildFails_RemovesPrivateImageWithoutSaving()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(exitCode: 17, error: ["build failed"]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var exception = await Assert.ThrowsAsync<ProcessFailedException>(() => runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp", OutputPath = "out" },
            [], [], null, TestContext.Current.CancellationToken));

        Assert.Equal(17, exception.ExitCode);
        Assert.Collection(
            runner.ProcessSpecs,
            build => Assert.Equal("build", build.ArgumentList![0]),
            remove => Assert.StartsWith("rmi \"myapp:aspire-archive-", remove.Arguments, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildImageAsync_PreservesProcessFailureOutput()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(exitCode: 42, error: ["build failed"]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var exception = await Assert.ThrowsAsync<ProcessFailedException>(() => runtime.BuildImageAsync(
            "context", "Dockerfile",
            new ContainerImageBuildOptions { ImageName = "myapp" },
            [], [], null, TestContext.Current.CancellationToken));

        Assert.Equal(42, exception.ExitCode);
        Assert.Equal(["build failed"], exception.ProcessOutput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeOperations_PropagateCancellationAndDisposeProcess(bool build)
    {
        var runner = new TestProcessRunner();
        runner.EnqueuePending(new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        using var cancellation = new CancellationTokenSource();

        var operation = build
            ? runtime.BuildImageAsync("context", "Dockerfile", new ContainerImageBuildOptions { ImageName = "myapp" }, [], [], null, cancellation.Token)
            : runtime.CheckIfRunningAsync(cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, Assert.Single(runner.Disposables).DisposeCallCount);
    }

    [Theory]
    [InlineData(Architecture.X64, false)]
    [InlineData(Architecture.Arm64, false)]
    [InlineData(Architecture.Arm64, true)]
    public async Task DockerfilePublishing_DefaultPlatformBuildsOnlyOnX64Host(Architecture hostArchitecture, bool hostPlatform)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var workspace = TemporaryWorkspace.Create(output);
        var runner = new TestProcessRunner();
        builder.Services.AddSingleton<IProcessRunner>(runner);
        builder.Services.Configure<DcpOptions>(options => options.ContainerRuntime = "wslc");
        builder.Services.AddKeyedSingleton<IContainerRuntime>(KnownContainerRuntimes.Wslc, (services, _) =>
            new WslcContainerRuntime(services.GetRequiredService<ILogger<WslcContainerRuntime>>(), runner) { HostArchitecture = hostArchitecture });
        // Publish mode defaults Dockerfile builds to linux/amd64.
        var resource = builder.AddDockerfile("program", workspace.WorkspaceRoot.FullName);
        if (hostPlatform)
        {
            resource.WithContainerBuildOptions(options => options.TargetPlatform = null);
        }
        using var app = builder.Build();
        var manager = app.Services.GetRequiredService<IResourceContainerImageManager>();

        if (hostArchitecture == Architecture.X64 || hostPlatform)
        {
            await manager.BuildImageAsync(resource.Resource, TestContext.Current.CancellationToken);
            Assert.Equal(2, runner.ProcessSpecs.Count);
            Assert.Equal("build", runner.ProcessSpecs[1].ArgumentList![0]);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => manager.BuildImageAsync(resource.Resource, TestContext.Current.CancellationToken));
            Assert.StartsWith("WSLc cannot build Dockerfile images for 'linux/amd64' on this arm64 host.", exception.Message, StringComparison.Ordinal);
            Assert.Single(runner.ProcessSpecs);
        }
        Assert.Equal("container ls -n 1", runner.ProcessSpecs[0].Arguments);
    }

    [Fact]
    public async Task DockerfilePublishing_WritesArchiveDestination()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var workspace = TemporaryWorkspace.Create(output);
        var runner = CreateSaveProcessRunner(includeOciLayout: true);
        builder.Services.AddSingleton<IProcessRunner>(runner);
        builder.Services.Configure<DcpOptions>(options => options.ContainerRuntime = "wslc");

        var archivePath = Path.Combine(workspace.WorkspaceRoot.FullName, "archives", "program.tar");
        var resource = builder.AddDockerfile("program", workspace.WorkspaceRoot.FullName)
            .WithContainerBuildOptions(options =>
            {
                options.TargetPlatform = null;
                options.Destination = ContainerImageDestination.Archive;
                options.ImageFormat = ContainerImageFormat.Oci;
                options.OutputPath = archivePath;
                options.LocalImageName = "archived-program";
                options.LocalImageTag = "v1";
            });
        using var app = builder.Build();
        var manager = app.Services.GetRequiredService<IResourceContainerImageManager>();

        await manager.BuildImageAsync(resource.Resource, TestContext.Current.CancellationToken);

        Assert.Collection(
            runner.ProcessSpecs,
            check => Assert.Equal("container ls -n 1", check.Arguments),
            build => Assert.Equal("build", build.ArgumentList![0]),
            save => Assert.Equal("save", save.ArgumentList![0]),
            remove => Assert.StartsWith("rmi \"archived-program:aspire-archive-", remove.Arguments, StringComparison.Ordinal));
        Assert.Equal(["archived-program:v1"], TestContainerImageArchive.ReadDockerImageReferences(archivePath));
        using var index = JsonDocument.Parse(TestContainerImageArchive.ReadEntryText(archivePath, "index.json"));
        var annotations = Assert.Single(index.RootElement.GetProperty("manifests").EnumerateArray()).GetProperty("annotations");
        Assert.Equal("docker.io/library/archived-program:v1", annotations.GetProperty("io.containerd.image.name").GetString());
        Assert.Equal("v1", annotations.GetProperty("org.opencontainers.image.ref.name").GetString());
    }

    [Fact]
    public async Task ImageOperations_UseSharedWslcCommands()
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddContainerRegistry("registry", "registry.example.com");
        var resource = builder.AddContainer("myapp", "myapp", "latest").WithContainerRegistry(registry);

        await runtime.TagImageAsync("myapp:latest", "myapp:next", TestContext.Current.CancellationToken);
        await runtime.PushImageAsync(resource.Resource, TestContext.Current.CancellationToken);
        await runtime.LoginToRegistryAsync("registry.example.com", "user", "password", TestContext.Current.CancellationToken);
        await runtime.RemoveImageAsync("myapp:next", TestContext.Current.CancellationToken);

        Assert.Collection(runner.ProcessSpecs,
            spec => Assert.Equal("tag \"myapp:latest\" \"myapp:next\"", spec.Arguments),
            spec => Assert.Equal("tag \"myapp:latest\" \"registry.example.com/myapp:latest\"", spec.Arguments),
            spec => Assert.Equal("push \"registry.example.com/myapp:latest\"", spec.Arguments),
            spec =>
            {
                Assert.Equal("login --username \"user\" --password-stdin \"registry.example.com\"", spec.Arguments);
                Assert.Equal("password", spec.StandardInputContent);
            },
            spec => Assert.Equal("rmi \"myapp:next\"", spec.Arguments));
        Assert.All(runner.ProcessSpecs, spec => Assert.Equal("wslc", spec.ExecutablePath));
    }

    [Fact]
    public async Task InspectImageConfigAsync_ParsesNativeJson()
    {
        const string json = """[{"Config":{"Entrypoint":["dotnet","app.dll"],"Cmd":["--urls"],"WorkingDir":"/app"}}]""";
        var runner = new TestProcessRunner();
        runner.EnqueueResult(output: [json]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        const string imageName = "registry/image\\\" --help";

        var result = await runtime.InspectImageConfigAsync(imageName, TestContext.Current.CancellationToken);

        Assert.Equal(["image", "inspect", imageName, "--format", "json"], Assert.Single(runner.ProcessSpecs).ArgumentList);
        Assert.Equal(ContainerImageInspectionStatus.Succeeded, result.Status);
        Assert.Equal(json, result.RawJson);
        Assert.True(result.TryGetConfig(out var config));
        Assert.Equal(["dotnet", "app.dll"], config.Entrypoint);
        Assert.Equal(["--urls"], config.Command);
        Assert.Equal("/app", config.WorkingDirectory);
    }

    [Fact]
    public async Task InspectImageConfigAsync_AllowsNullEntrypointAndCommand()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(output: ["""[{"Config":{"Entrypoint":null,"Cmd":null,"WorkingDir":""}}]"""]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var result = await runtime.InspectImageConfigAsync("image", TestContext.Current.CancellationToken);

        Assert.True(result.TryGetConfig(out var config));
        Assert.Empty(config.Entrypoint);
        Assert.Empty(config.Command);
        Assert.Equal("", config.WorkingDirectory);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("""[{"Config":{}},{"Config":{}}]""")]
    [InlineData("""[{"Config":{"Cmd":42}}]""")]
    public async Task InspectImageConfigAsync_ReportsInvalidMetadata(string json)
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(output: [json]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var result = await runtime.InspectImageConfigAsync("image", TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Failed, result.Status);
        Assert.Equal("WSLc returned invalid image configuration for 'image'.", result.ErrorMessage);
        Assert.False(result.TryGetConfig(out _));
    }

    [Fact]
    public async Task InspectImageConfigAsync_ReportsCommandFailure()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult(exitCode: 1, error: ["image not found"]);
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);

        var result = await runtime.InspectImageConfigAsync("image", TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Failed, result.Status);
        Assert.Contains("image not found", result.ErrorMessage);
    }

    [Fact]
    public async Task UnsupportedOperations_DoNotStartProcesses()
    {
        var runner = new TestProcessRunner();
        var runtime = new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "app", WorkingDirectory = "out" };

        var up = await Assert.ThrowsAsync<DistributedApplicationException>(() => runtime.ComposeUpAsync(context, TestContext.Current.CancellationToken));
        var down = await Assert.ThrowsAsync<DistributedApplicationException>(() => runtime.ComposeDownAsync(context, TestContext.Current.CancellationToken));
        var list = await Assert.ThrowsAsync<DistributedApplicationException>(() => runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken));
        Assert.Equal("WSLc does not support Docker Compose deployment or management. Set ASPIRE_CONTAINER_RUNTIME to docker or podman for Compose operations.", up.Message);
        Assert.Equal(up.Message, down.Message);
        Assert.Equal(up.Message, list.Message);

        var inspection = await runtime.InspectImageManifestAsync("image", TestContext.Current.CancellationToken);
        Assert.Equal(ContainerImageInspectionStatus.Unsupported, inspection.Status);
        Assert.Empty(runner.ProcessSpecs);
    }

    private static TestProcessRunner CreateSaveProcessRunner(bool includeOciLayout)
    {
        // `wslc save --output <path> <image>` writes the same hybrid archive as Docker Engine 25+: a familiar
        // RepoTags name in manifest.json, plus an OCI index whose root descriptor carries a tag-only ref.name
        // and the canonical containerd image name:
        //   manifest.json  [{"RepoTags":["myapp:aspire-archive-<guid>"], ...}]
        //   index.json     {"manifests":[{"annotations":{"io.containerd.image.name":"docker.io/library/myapp:aspire-archive-<guid>",
        //                                                "org.opencontainers.image.ref.name":"aspire-archive-<guid>"}, ...}]}
        return new TestProcessRunner
        {
            RunCallback = spec =>
            {
                if (spec.ArgumentList is ["save", "--output", var archivePath, var imageReference])
                {
                    var separator = imageReference.LastIndexOf(':');
                    var (repository, tag) = (imageReference[..separator], imageReference[(separator + 1)..]);
                    (string Name, string Contents)[] dockerEntries =
                    [
                        ("manifest.json", $$"""[{"Config":"config.json","RepoTags":["{{imageReference}}"],"Layers":["layer.tar"]}]"""),
                        ("repositories", $$$"""{"{{{repository}}}":{"{{{tag}}}":"layer"}}""")
                    ];
                    (string Name, string Contents)[] ociEntries =
                    [
                        ("oci-layout", """{"imageLayoutVersion":"1.0.0"}"""),
                        ("index.json", $$$"""
                            {"schemaVersion":2,"manifests":[{"mediaType":"application/vnd.oci.image.manifest.v1+json",
                            "digest":"sha256:0000000000000000000000000000000000000000000000000000000000000000","size":1,
                            "annotations":{"io.containerd.image.name":"docker.io/library/{{{imageReference}}}",
                            "org.opencontainers.image.ref.name":"{{{tag}}}"}}]}
                            """)
                    ];
                    TestContainerImageArchive.WriteArchive(
                        archivePath,
                        "layer",
                        includeOciLayout ? [.. dockerEntries, .. ociEntries] : dockerEntries);
                }
            }
        };
    }
}
