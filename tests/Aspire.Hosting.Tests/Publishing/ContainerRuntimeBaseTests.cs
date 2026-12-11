// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRECONTAINERRUNTIME001

using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Publishing;

[Trait("Partition", "4")]
public class ContainerRuntimeBaseTests(ITestOutputHelper outputHelper)
{
    public static TheoryData<string> BuildRuntimes => OperatingSystem.IsWindows()
        ? new() { KnownContainerRuntimes.Docker, KnownContainerRuntimes.Podman, KnownContainerRuntimes.Wslc }
        : new() { KnownContainerRuntimes.Docker, KnownContainerRuntimes.Podman };

    [Theory]
    [MemberData(nameof(BuildRuntimes))]
    public async Task BuildImageAsync_PreservesRootContext(string runtimeName)
    {
        var runner = new TestProcessRunner();
        var runtime = CreateRuntime(runtimeName, runner);
        var rootPath = Path.GetPathRoot(Path.GetFullPath("context"))!;

        await runtime.BuildImageAsync(rootPath, Path.Combine(rootPath, "Dockerfile"),
            new ContainerImageBuildOptions { ImageName = "myapp" },
            [], [], null, TestContext.Current.CancellationToken);

        Assert.Equal(rootPath, runner.ProcessSpecs[^1].ArgumentList![^1]);
    }

    [Theory]
    [MemberData(nameof(BuildRuntimes))]
    public async Task BuildImageAsync_PreservesArgumentBoundaries(string runtimeName)
    {
        var runner = new TestProcessRunner();
        var runtime = CreateRuntime(runtimeName, runner);
        var contextPath = Path.GetFullPath("context with spaces");
        var dockerfile = Path.Combine(contextPath, "Dockerfile");
        const string secretPath = """C:\secrets with spaces\team,a\config "quoted".json""";
        const string stage = "stage with spaces";
        var values = new Dictionary<string, string?>
        {
            ["CONFIG"] = """{"mode":"prod"}""",
            ["MESSAGE"] = """say "hello world" """,
            ["PATH"] = """C:\path with spaces\trailing\""",
            ["QUOTED_PATH"] = """C:\path\"quoted"\file""",
            ["EMPTY"] = "",
            [$"ASPIRE_BUILD_ARG_{Guid.NewGuid():N}"] = null
        };

        await runtime.BuildImageAsync(contextPath, dockerfile,
            new ContainerImageBuildOptions { ImageName = "myapp", Tag = "latest" },
            values,
            new()
            {
                ["file"] = new(secretPath, BuildImageSecretType.File),
                ["token"] = new("secret-value", BuildImageSecretType.Environment),
                ["inherited"] = new(null, BuildImageSecretType.Environment)
            },
            stage, TestContext.Current.CancellationToken);

        var spec = runner.ProcessSpecs[^1];
        var expected = new List<string>();
        if (runtimeName == KnownContainerRuntimes.Docker)
        {
            expected.Add("buildx");
        }
        expected.AddRange(["build", "--file", dockerfile, "--tag", "myapp:latest"]);
        foreach (var (key, value) in values)
        {
            if (runtimeName == KnownContainerRuntimes.Wslc && value is null)
            {
                continue;
            }
            expected.AddRange(["--build-arg", value is null ? key : $"{key}={value}"]);
        }
        expected.AddRange([
            "--secret", runtimeName == KnownContainerRuntimes.Podman
                ? $"id=file,type=file,src={secretPath}"
                : "id=file,type=file,\"src=C:\\secrets with spaces\\team,a\\config \"\"quoted\"\".json\"",
            "--secret", "id=token,type=env,env=TOKEN",
            "--secret", runtimeName == KnownContainerRuntimes.Podman ? "id=inherited,type=env" : "id=inherited,type=env,env=INHERITED",
            "--target", stage, contextPath]);
        Assert.Null(spec.Arguments);
        Assert.Equal(expected, spec.ArgumentList);
        Assert.Equal("secret-value", spec.EnvironmentVariables["TOKEN"]);
    }

    [Theory]
    [InlineData(@"C:\team,a\.npmrc", "\"src=C:\\team,a\\.npmrc\"")]
    [InlineData("path\"quoted", "\"src=path\"\"quoted\"")]
    [InlineData("path\r\nnext", "\"src=path\r\nnext\"")]
    [InlineData(@"C:\plain\.npmrc", @"src=C:\plain\.npmrc")]
    public void BuildSecrets_EncodesCsvFieldsOnlyWhenRequested(string path, string expectedSource)
    {
        var secrets = new Dictionary<string, BuildImageSecretValue>
        {
            ["npmrc"] = new(path, BuildImageSecretType.File)
        };

        Assert.Equal(
            ["--secret", $"id=npmrc,type=file,{expectedSource}"],
            ContainerRuntimeBase<DockerContainerRuntime>.BuildSecrets(secrets, useCsv: true));
        Assert.Equal(
            ["--secret", $"id=npmrc,type=file,src={path}"],
            ContainerRuntimeBase<PodmanContainerRuntime>.BuildSecrets(secrets, useCsv: false));
    }

    private static IContainerRuntime CreateRuntime(string runtimeName, TestProcessRunner runner) => runtimeName switch
    {
        KnownContainerRuntimes.Docker => new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner),
        KnownContainerRuntimes.Podman => new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, runner),
        KnownContainerRuntimes.Wslc => new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner),
        _ => throw new ArgumentOutOfRangeException(nameof(runtimeName))
    };

    [Fact]
    public async Task CopyImageFilesUsesStoppedContainerAndArgumentLists()
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        var processRunner = new CapturingProcessRunner();
        var runtime = new TestContainerRuntime(processRunner);
        const string image = "registry/image\\\" --help";

        await runtime.CopyFilesFromImageAsync(image, "/app/dist/", workspace.Path, TestContext.Current.CancellationToken);

        var create = Assert.IsAssignableFrom<IReadOnlyList<string>>(processRunner.ArgumentLists[0]);
        var container = create[4];
        Assert.StartsWith("aspire-files-", container);
        Assert.Collection(processRunner.ArgumentLists,
            arguments => Assert.Equal(["create", "--pull", "never", "--name", container, "--entrypoint", "/bin/true", image], arguments),
            arguments => Assert.Equal(["cp", $"{container}:/app/dist/.", workspace.Path], arguments),
            arguments => Assert.Equal(["rm", "--force", "--volumes", container], arguments));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CopyImageFilesCleansUpAfterCreationOrCopyFailure(int failedCommand)
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        var results = failedCommand == 0
            ? new[] { new ProcessResult(1, ["creation failed"]), new ProcessResult(0) }
            : [new ProcessResult(0), new ProcessResult(1, ["copy failed"]), new ProcessResult(0)];
        var processRunner = new CapturingProcessRunner(results);
        var runtime = new TestContainerRuntime(processRunner);

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            runtime.CopyFilesFromImageAsync("image", "/dist", workspace.Path, TestContext.Current.CancellationToken));

        Assert.Contains(failedCommand == 0 ? "creation failed" : "copy failed", exception.Message);
        Assert.Equal(failedCommand + 2, processRunner.ArgumentLists.Count);
        var create = Assert.IsAssignableFrom<IReadOnlyList<string>>(processRunner.ArgumentLists[0]);
        Assert.Equal(["rm", "--force", "--volumes", create[4]], processRunner.ArgumentLists.Last());
    }

    [Fact]
    public async Task CopyImageFilesReportsCleanupFailure()
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        var processRunner = new CapturingProcessRunner([new ProcessResult(0), new ProcessResult(0), new ProcessResult(1, ["cleanup failed"])]);
        var runtime = new TestContainerRuntime(processRunner);

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            runtime.CopyFilesFromImageAsync("image", "/dist", workspace.Path, TestContext.Current.CancellationToken));

        Assert.Contains("cleanup failed", exception.Message);
    }

    [Fact]
    public async Task CopyImageFilesPreservesCopyAndCleanupFailures()
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        var processRunner = new CapturingProcessRunner([new ProcessResult(0), new ProcessResult(1, ["copy failed"]), new ProcessResult(1, ["cleanup failed"])]);
        var runtime = new TestContainerRuntime(processRunner);

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            runtime.CopyFilesFromImageAsync("image", "/dist", workspace.Path, TestContext.Current.CancellationToken));

        Assert.Collection(exception.InnerExceptions,
            error => Assert.Contains("copy failed", error.Message),
            error => Assert.Contains("cleanup failed", error.Message));
    }

    [Fact]
    public async Task CopyImageFilesCleansUpAfterCancellation()
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        using var cancellation = new CancellationTokenSource();
        var processRunner = new CapturingProcessRunner
        {
            RunCallback = spec =>
            {
                if (spec.ArgumentList![0] == "cp")
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<ProcessResult>(cancellation.Token);
                }
                return Task.FromResult(new ProcessResult(0));
            }
        };
        var runtime = new TestContainerRuntime(processRunner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.CopyFilesFromImageAsync("image", "/dist", workspace.Path, cancellation.Token));

        Assert.Equal(3, processRunner.ArgumentLists.Count);
        var create = Assert.IsAssignableFrom<IReadOnlyList<string>>(processRunner.ArgumentLists[0]);
        Assert.Equal(["rm", "--force", "--volumes", create[4]], processRunner.ArgumentLists.Last());
    }

    [Fact]
    public async Task CopyImageFilesDoesNotCreateContainerWhenAlreadyCancelled()
    {
        using var workspace = Aspire.Tests.Utils.TemporaryWorkspace.Create(outputHelper);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var processRunner = new CapturingProcessRunner();
        var runtime = new TestContainerRuntime(processRunner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.CopyFilesFromImageAsync("image", "/dist", workspace.Path, cancellation.Token));

        Assert.Empty(processRunner.ArgumentLists);
    }

    [Fact]
    public async Task ExecuteContainerCommandAsync_IncludesCapturedOutputInFailureMessage()
    {
        var runtime = new TestContainerRuntime();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            runtime.RunFailingCommandAsync()).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains("Test command failed with exit code 1.", exception.Message);
        Assert.Contains("stdout-final-line", exception.Message);
        Assert.Contains("stderr-final-line", exception.Message);
    }

    [Fact]
    public async Task ExecuteContainerCommandForOutputAsync_ReturnsStdoutOnly()
    {
        var runtime = new TestContainerRuntime();

        var output = await runtime.RunCommandForOutputAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("stdout-only", output);
    }

    [Fact]
    public async Task InspectImageCommandsPreserveUntrustedImageNameAsSingleArgument()
    {
        var processRunner = new CapturingProcessRunner();
        var runtime = new TestContainerRuntime(processRunner);
        const string imageName = "registry/image\\\" --help";

        await runtime.InspectImageConfigAsync(imageName, TestContext.Current.CancellationToken);
        await runtime.InspectImageManifestAsync(imageName, TestContext.Current.CancellationToken);

        Assert.Collection(
            processRunner.ArgumentLists,
            arguments =>
            {
                Assert.Equal(
                    [
                        "image",
                        "inspect",
                        imageName,
                        "--format",
                        """{"Entrypoint":{{json .Config.Entrypoint}},"Cmd":{{json .Config.Cmd}},"WorkingDir":{{json .Config.WorkingDir}}}"""
                    ],
                    arguments);
            },
            arguments => Assert.Equal(["manifest", "inspect", "--verbose", imageName], arguments));
    }

    [Fact]
    public async Task DockerInspectionReturnsTypedResults()
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """{"Entrypoint":["dotnet","/app/app.dll"],"Cmd":["--urls"],"WorkingDir":"/app"}"""
            ]),
            new ProcessResult(0,
            [
                """
                [
                  {
                    "Descriptor": {
                      "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                      "platform": { "os": "linux", "architecture": "amd64" }
                    }
                  }
                ]
                """
            ])
        ]);
        var runtime = new TestContainerRuntime(processRunner);

        var configResult = await runtime.InspectImageConfigAsync(
            "example/image:tag",
            TestContext.Current.CancellationToken);
        var manifestResult = await runtime.InspectImageManifestAsync(
            "example/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, configResult.Status);
        Assert.True(configResult.TryGetConfig(out var config));
        Assert.Equal(["dotnet", "/app/app.dll"], config.Entrypoint);
        Assert.Equal(["--urls"], config.Command);
        Assert.Equal("/app", config.WorkingDirectory);
        Assert.Equal(ContainerImageInspectionStatus.Succeeded, manifestResult.Status);
        Assert.True(manifestResult.TryGetManifest("linux", "amd64", out var manifest));
        Assert.Equal("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", manifest.Digest);
    }

    [Fact]
    public async Task ContainerRuntimeInspectionDefaultsToUnsupported()
    {
        IContainerRuntime runtime = new UnsupportedInspectionContainerRuntime();

        var configResult = await runtime.InspectImageConfigAsync(
            "example/image:tag",
            TestContext.Current.CancellationToken);
        var manifestResult = await runtime.InspectImageManifestAsync(
            "example/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Unsupported, configResult.Status);
        Assert.False(configResult.TryGetConfig(out _));
        Assert.Equal(ContainerImageInspectionStatus.Unsupported, manifestResult.Status);
        Assert.False(manifestResult.TryGetManifest("linux", "amd64", out _));
    }

    [Fact]
    public void ContainerRuntimeImplementationsCanCreateInspectionResults()
    {
        var config = new ContainerImageConfig(["dotnet"], ["app.dll"], "/app");
        var configResult = ContainerImageConfigInspectionResult.Success(config, """{"config":true}""");
        var configFailure = ContainerImageConfigInspectionResult.Failure("config failed", """{"error":true}""");
        var manifest = new ContainerImageManifest(
            "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "linux",
            "amd64");
        var manifestResult = ContainerImageManifestInspectionResult.Success([manifest], """{"manifest":true}""");
        var manifestFailure = ContainerImageManifestInspectionResult.Failure("manifest failed", """{"error":true}""");

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, configResult.Status);
        Assert.True(configResult.TryGetConfig(out var inspectedConfig));
        Assert.Same(config, inspectedConfig);
        Assert.Equal("""{"config":true}""", configResult.RawJson);
        Assert.Equal(ContainerImageInspectionStatus.Failed, configFailure.Status);
        Assert.Equal("config failed", configFailure.ErrorMessage);
        Assert.Equal("""{"error":true}""", configFailure.RawJson);
        Assert.False(configFailure.TryGetConfig(out _));
        Assert.Equal(ContainerImageInspectionStatus.Unsupported, ContainerImageConfigInspectionResult.Unsupported.Status);

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, manifestResult.Status);
        Assert.True(manifestResult.TryGetManifest("LINUX", "AMD64", out var inspectedManifest));
        Assert.Same(manifest, inspectedManifest);
        Assert.Equal("""{"manifest":true}""", manifestResult.RawJson);
        Assert.Equal(ContainerImageInspectionStatus.Failed, manifestFailure.Status);
        Assert.Equal("manifest failed", manifestFailure.ErrorMessage);
        Assert.Equal("""{"error":true}""", manifestFailure.RawJson);
        Assert.False(manifestFailure.TryGetManifest("linux", "amd64", out _));
        Assert.Equal(ContainerImageInspectionStatus.Unsupported, ContainerImageManifestInspectionResult.Unsupported.Status);
    }

    [Fact]
    public void ContainerImageConfigSnapshotsCallerLists()
    {
        var entrypoint = new List<string> { "dotnet" };
        var command = new List<string> { "app.dll", "--urls" };
        var config = new ContainerImageConfig(entrypoint, command, "/app");

        entrypoint.Clear();
        command[0] = "other.dll";
        command.Clear();

        Assert.Equal(["dotnet"], config.Entrypoint);
        Assert.Equal(["app.dll", "--urls"], config.Command);
        Assert.IsNotType<string[]>(config.Entrypoint);
        Assert.IsNotType<string[]>(config.Command);
    }

    [Fact]
    public void ContainerImageManifestInspectionResultSnapshotsCallerList()
    {
        var manifest = new ContainerImageManifest(
            "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "linux",
            "amd64");
        var manifests = new List<ContainerImageManifest> { manifest };
        var result = ContainerImageManifestInspectionResult.Success(manifests);

        manifests.Clear();

        Assert.True(result.TryGetManifest("linux", "amd64", out var inspectedManifest));
        Assert.Same(manifest, inspectedManifest);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("sha256:")]
    [InlineData("sha256:not-a-hex-digest")]
    [InlineData("sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("sha512:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ContainerImageManifestRejectsInvalidDigests(string digest)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new ContainerImageManifest(digest, "linux", "amd64"));

        Assert.Equal("digest", exception.ParamName);
    }

    [Fact]
    public async Task DockerIgnoresManifestsWithInvalidDigests()
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """
                [
                  {
                    "Descriptor": {
                      "digest": "sha256:not-a-hex-digest",
                      "platform": { "os": "linux", "architecture": "amd64" }
                    }
                  }
                ]
                """
            ])
        ]);
        var runtime = new TestContainerRuntime(processRunner);

        var result = await runtime.InspectImageManifestAsync(
            "example/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, result.Status);
        Assert.False(result.TryGetManifest("linux", "amd64", out _));
    }

    [Fact]
    public async Task PodmanInspectsRemoteImageManifestsUsingRegistryTransport()
    {
        var processRunner = new CapturingProcessRunner();
        var runtime = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, processRunner);
        const string maliciousImageName = "registry/image\\\" --help";

        await runtime.InspectImageManifestAsync(maliciousImageName, TestContext.Current.CancellationToken);
        await runtime.InspectImageManifestAsync("docker://registry/image:tag", TestContext.Current.CancellationToken);

        Assert.Collection(
            processRunner.ArgumentLists,
            arguments => Assert.Equal(["manifest", "inspect", $"docker://{maliciousImageName}"], arguments),
            arguments => Assert.Equal(["manifest", "inspect", "docker://registry/image:tag"], arguments));
    }

    [Fact]
    public async Task PodmanReturnsTypedManifestFromNativeIndex()
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """
                {
                  "manifests": [
                    {
                      "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                      "platform": { "os": "linux", "architecture": "amd64" }
                    },
                    {
                      "digest": "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                      "platform": { "os": "linux", "architecture": "arm64" }
                    }
                  ]
                }
                """
            ])
        ]);
        var runtime = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, processRunner);

        var result = await runtime.InspectImageManifestAsync(
            "registry/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, result.Status);
        Assert.True(result.TryGetManifest("linux", "amd64", out var manifest));
        Assert.Equal("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", manifest.Digest);
        Assert.False(result.TryGetManifest("windows", "amd64", out _));
        Assert.Contains("\"manifests\"", result.RawJson);
    }

    [Fact]
    public async Task PodmanResolvesDigestForPlainSingleImageManifest()
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """{ "schemaVersion": 2, "config": { "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" }, "layers": [] }"""
            ]),
            new ProcessResult(0),
            new ProcessResult(0,
            [
                """{ "Digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Os": "linux", "Architecture": "amd64" }"""
            ])
        ]);
        var runtime = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, processRunner);
        const string maliciousImageName = "registry/image\\\" --help:tag";

        var result = await runtime.InspectImageManifestAsync(
            $"docker://{maliciousImageName}",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Succeeded, result.Status);
        Assert.True(result.TryGetManifest("linux", "amd64", out var manifest));
        Assert.Equal("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", manifest.Digest);
        Assert.Equal("linux", manifest.OperatingSystem);
        Assert.Equal("amd64", manifest.Architecture);
        Assert.Collection(
            processRunner.ArgumentLists,
            arguments => Assert.Equal(["manifest", "inspect", $"docker://{maliciousImageName}"], arguments),
            arguments => Assert.Equal(["pull", $"docker://{maliciousImageName}"], arguments),
            arguments => Assert.Equal(
                [
                    "image",
                    "inspect",
                    "--format",
                    """{"Digest":{{json .Digest}},"Os":{{json .Os}},"Architecture":{{json .Architecture}}}""",
                    maliciousImageName
                ],
                arguments));
    }

    [Fact]
    public async Task PodmanFailsInspectionWhenImageMetadataHasInvalidDigest()
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """{ "schemaVersion": 2, "config": { "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" }, "layers": [] }"""
            ]),
            new ProcessResult(0),
            new ProcessResult(0,
            [
                """{ "Digest": "sha256:not-a-hex-digest", "Os": "linux", "Architecture": "amd64" }"""
            ])
        ]);
        var runtime = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, processRunner);

        var result = await runtime.InspectImageManifestAsync(
            "registry/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Failed, result.Status);
        Assert.Equal("Podman did not return an immutable digest for image 'registry/image:tag'.", result.ErrorMessage);
        Assert.False(result.TryGetManifest("linux", "amd64", out _));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{ "Digest": 123, "Os": "linux", "Architecture": "amd64" }""")]
    public async Task PodmanFailsInspectionWhenImageMetadataIsMalformed(string imageMetadata)
    {
        var processRunner = new CapturingProcessRunner(
        [
            new ProcessResult(0,
            [
                """{ "schemaVersion": 2, "config": { "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" }, "layers": [] }"""
            ]),
            new ProcessResult(0),
            new ProcessResult(0, [imageMetadata])
        ]);
        var runtime = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, processRunner);

        var result = await runtime.InspectImageManifestAsync(
            "registry/image:tag",
            TestContext.Current.CancellationToken);

        Assert.Equal(ContainerImageInspectionStatus.Failed, result.Status);
        Assert.StartsWith("Podman returned invalid image metadata for 'registry/image:tag':", result.ErrorMessage);
        Assert.False(result.TryGetManifest("linux", "amd64", out _));
    }

    [Fact]
    public async Task LoginToRegistryAsync_SerializesOverlappingLoginsToDifferentRegistries()
    {
        var processRunner = new TestProcessRunner();
        var firstResult = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        processRunner.EnqueuePending(firstResult.Task);
        processRunner.EnqueuePending(secondResult.Task);
        var concurrency = TrackLoginConcurrency(processRunner);
        var runtime = new TestContainerRuntime(processRunner);

        var firstLogin = runtime.LoginToRegistryAsync("first.azurecr.io", "user", "first-password", CancellationToken.None);
        var secondLogin = runtime.LoginToRegistryAsync("second.azurecr.io", "user", "second-password", CancellationToken.None);

        // Both pipeline login steps have been invoked, but only the first login command may be updating credentials.
        var first = Assert.Single(processRunner.ProcessSpecs);
        Assert.Equal("first-password", first.StandardInputContent);
        Assert.False(secondLogin.IsCompleted);

        firstResult.SetResult(new ProcessResult(0));
        await firstLogin.WaitAsync(TimeSpan.FromSeconds(30));

        var second = await concurrency.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("second-password", second.StandardInputContent);
        Assert.Equal(1, processRunner.Disposables[0].DisposeCallCount);

        secondResult.SetResult(new ProcessResult(0));
        await secondLogin.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, concurrency.MaxActive);
    }

    [Fact]
    public async Task LoginToRegistryAsync_CanceledWhileWaitingDoesNotStartLogin()
    {
        var processRunner = new TestProcessRunner();
        var firstResult = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        processRunner.EnqueuePending(firstResult.Task);
        var runtime = new TestContainerRuntime(processRunner);
        using var cts = new CancellationTokenSource();

        var firstLogin = runtime.LoginToRegistryAsync("first.azurecr.io", "user", "first-password", CancellationToken.None);
        var secondLogin = runtime.LoginToRegistryAsync("second.azurecr.io", "user", "second-password", cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondLogin).WaitAsync(TimeSpan.FromSeconds(30));

        var first = Assert.Single(processRunner.ProcessSpecs);
        Assert.Equal("first-password", first.StandardInputContent);
        firstResult.SetResult(new ProcessResult(0));
        await firstLogin.WaitAsync(TimeSpan.FromSeconds(30));

        // A canceled waiter must not leave the login lock held.
        await runtime.LoginToRegistryAsync("third.azurecr.io", "user", "third-password", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Collection(
            processRunner.ProcessSpecs,
            spec => Assert.Equal("first-password", spec.StandardInputContent),
            spec => Assert.Equal("third-password", spec.StandardInputContent));
    }

    private static LoginConcurrency TrackLoginConcurrency(TestProcessRunner processRunner)
    {
        var concurrency = new LoginConcurrency();
        processRunner.RunCallback = spec =>
        {
            // The runner records the process disposable before invoking the callback.
            var disposable = processRunner.Disposables[^1];
            disposable.OnDisposeAsync = () =>
            {
                Interlocked.Decrement(ref concurrency.Active);
                return ValueTask.CompletedTask;
            };

            var active = Interlocked.Increment(ref concurrency.Active);
            concurrency.MaxActive = Math.Max(concurrency.MaxActive, active);

            if (processRunner.ProcessSpecs.Count == 2)
            {
                concurrency.SecondStarted.TrySetResult(spec);
            }
        };

        return concurrency;
    }

    private sealed class LoginConcurrency
    {
        public int Active;

        public int MaxActive { get; set; }

        public TaskCompletionSource<ProcessSpec> SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TestContainerRuntime(IProcessRunner? processRunner = null, string? runtimeExecutable = null) : ContainerRuntimeBase<TestContainerRuntime>(NullLogger<TestContainerRuntime>.Instance, processRunner ?? new DefaultProcessRunner())
    {
        protected override string RuntimeExecutable => runtimeExecutable ?? (OperatingSystem.IsWindows() ? "cmd" : "sh");

        public override string Name => "test-runtime";

        public override Task<bool> CheckIfRunningAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(true);
        }

        public override Task BuildImageAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options, Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task RunFailingCommandAsync(CancellationToken cancellationToken = default)
        {
            return ExecuteContainerCommandAsync(
                OperatingSystem.IsWindows()
                    ? "/c \"echo stdout-final-line & echo stderr-final-line 1>&2 & exit /b 1\""
                    : "-c \"echo stdout-final-line; echo stderr-final-line 1>&2; exit 1\"",
                "Test command failed with exit code {ExitCode}.",
                "Test command succeeded.",
                "Test command failed with exit code {0}.",
                cancellationToken);
        }

        public Task<string> RunCommandForOutputAsync(CancellationToken cancellationToken = default)
        {
            return ExecuteContainerCommandForOutputAsync(
                OperatingSystem.IsWindows()
                    ? "/c \"echo stdout-only& echo stderr-line 1>&2\""
                    : "-c \"echo stdout-only; echo stderr-line 1>&2\"",
                "test output",
                "test-image",
                cancellationToken);
        }
    }

    private sealed class UnsupportedInspectionContainerRuntime : IContainerRuntime
    {
        public string Name => "unsupported-inspection";

        public Task<bool> CheckIfRunningAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task BuildImageAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options, Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task TagImageAsync(string localImageName, string targetImageName, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RemoveImageAsync(string imageName, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PushImageAsync(IResource resource, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task LoginToRegistryAsync(string registryServer, string username, string password, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ComposeUpAsync(ComposeOperationContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ComposeDownAsync(ComposeOperationContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<ComposeServiceInfo>?> ComposeListServicesAsync(ComposeOperationContext context, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ComposeServiceInfo>?>(null);
    }

    private sealed class CapturingProcessRunner(IEnumerable<ProcessResult>? results = null) : IProcessRunner
    {
        private readonly Queue<ProcessResult> _results = new(results ?? []);

        public List<IReadOnlyList<string>?> ArgumentLists { get; } = [];
        public Func<ProcessSpec, Task<ProcessResult>>? RunCallback { get; init; }

        public Task<ProcessCaptureResult> RunAndCaptureTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            ReadOnlyMemory<byte> standardInput = default,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("This test runner supports only line execution.");

        public (Task<ProcessResult>, IAsyncDisposable) Run(ProcessSpec processSpec)
        {
            ArgumentLists.Add(processSpec.ArgumentList);
            if (RunCallback is not null)
            {
                return (RunCallback(processSpec), new NoOpAsyncDisposable());
            }
            var result = _results.Count > 0 ? _results.Dequeue() : new ProcessResult(0);
            foreach (var output in result.ProcessOutput)
            {
                processSpec.OnOutputData?.Invoke(output);
            }
            return (Task.FromResult(result), new NoOpAsyncDisposable());
        }

        private sealed class NoOpAsyncDisposable : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
