// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREPIPELINES003

using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests.Publishing;

public class DockerContainerRuntimeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null)]
    [InlineData(ContainerImageFormat.Docker)]
    [InlineData(ContainerImageFormat.Oci)]
    public async Task BuildImageAsync_ArchiveUsesIsolatedBuilder(ContainerImageFormat? imageFormat)
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = imageFormat
        };

        await runtime.BuildImageAsync(
            contextPath: "context",
            dockerfilePath: "Dockerfile",
            options: options,
            buildArguments: [],
            buildSecrets: [],
            stage: null,
            cancellationToken: CancellationToken.None);

        var archivePath = ResourceExtensions.GetContainerImageArchivePath("out", "myapp:latest");
        var outputType = imageFormat == ContainerImageFormat.Oci ? "type=oci" : "type=docker";
        var processSpecs = processRunner.ProcessSpecs;
        Assert.Equal(4, processSpecs.Count);
        Assert.Equal("buildx version", processSpecs[0].Arguments);
        var builderName = AssertAndGetBuilderName(processSpecs[1].Arguments);
        Assert.Equal(
            ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest", "--builder", builderName,
                "--output", $"{outputType},dest={archivePath}", GetNormalizedContextPath()],
            processSpecs[2].ArgumentList);
        Assert.Equal($"buildx rm \"{builderName}\"", processSpecs[3].Arguments);
    }

    [Fact]
    public async Task BuildImageAsync_ArchiveFileOutputPath_WritesThatFile()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var archivePath = Path.Combine("Images", "worker.tar");
        var options = new ContainerImageBuildOptions
        {
            ImageName = "worker",
            Tag = "latest",
            OutputPath = archivePath,
            ImageFormat = ContainerImageFormat.Oci
        };

        await BuildImageAsync(runtime, options);

        var processSpecs = processRunner.ProcessSpecs;
        var builderName = AssertAndGetBuilderName(processSpecs[1].Arguments);
        Assert.Equal(
            ["buildx", "build", "--file", "Dockerfile", "--tag", "worker:latest", "--builder", builderName,
                "--output", $"type=oci,dest={archivePath}", GetNormalizedContextPath()],
            processSpecs[2].ArgumentList);
    }

    [Fact]
    public async Task BuildImageAsync_ArchiveUsesUniqueIsolatedBuilders()
    {
        var processRunner = new TestProcessRunner();
        for (var i = 0; i < 8; i++)
        {
            processRunner.EnqueueResult();
        }

        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = ContainerImageFormat.Docker
        };

        await BuildImageAsync(runtime, options);
        await BuildImageAsync(runtime, options);

        var builderNames = processRunner.ProcessSpecs
            .Where(static spec => spec.Arguments is string arguments &&
                arguments.StartsWith("buildx create ", StringComparison.Ordinal))
            .Select(spec => AssertAndGetBuilderName(spec.Arguments))
            .ToArray();
        Assert.Equal(2, builderNames.Length);
        Assert.Equal(2, builderNames.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task BuildImageAsync_CancellationWaitsForIsolatedBuilderCleanup()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        var buildResult = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupResult = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        processRunner.EnqueuePending(buildResult.Task);
        processRunner.EnqueuePending(cleanupResult.Task);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = ContainerImageFormat.Docker
        };
        using var cancellation = new CancellationTokenSource();

        var buildTask = runtime.BuildImageAsync(
            contextPath: "context",
            dockerfilePath: "Dockerfile",
            options: options,
            buildArguments: [],
            buildSecrets: [],
            stage: null,
            cancellationToken: cancellation.Token);

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => processRunner.ProcessSpecs.Count == 3,
            "The Docker build should start.");
        await cancellation.CancelAsync();
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => processRunner.ProcessSpecs.Count == 4,
            "The isolated builder cleanup should start after cancellation.");

        var builderName = AssertAndGetBuilderName(processRunner.ProcessSpecs[1].Arguments);
        Assert.Equal($"buildx rm \"{builderName}\"", processRunner.ProcessSpecs[3].Arguments);
        try
        {
            Assert.False(buildTask.IsCompleted);
        }
        finally
        {
            cleanupResult.TrySetResult(new ProcessResult(0));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => buildTask).DefaultTimeout();
    }

    [Fact]
    public async Task BuildImageAsync_CleanupFailureDoesNotMaskBuildFailure()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(exitCode: 42, output: ["build failed"]);
        processRunner.EnqueueException(new InvalidOperationException("cleanup failed"));
        var logger = new FakeLogger<DockerContainerRuntime>();
        var runtime = new DockerContainerRuntime(logger, processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = ContainerImageFormat.Docker
        };

        var exception = await Assert.ThrowsAsync<ProcessFailedException>(
            () => BuildImageAsync(runtime, options));

        Assert.Equal(42, exception.ExitCode);
        Assert.Contains(
            logger.Collector.GetSnapshot(),
            log => log.Level == LogLevel.Warning &&
                log.Message.Contains("Failed to remove buildkit instance aspire-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, ContainerTargetPlatform.LinuxAmd64, "linux/amd64")]
    [InlineData(null, ContainerTargetPlatform.LinuxArm64, "linux/arm64")]
    [InlineData(null, ContainerTargetPlatform.AllLinux, "linux/amd64,linux/arm64")]
    [InlineData(ContainerImageFormat.Docker, null, null)]
    [InlineData(ContainerImageFormat.Docker, ContainerTargetPlatform.LinuxAmd64, "linux/amd64")]
    [InlineData(ContainerImageFormat.Docker, ContainerTargetPlatform.LinuxArm64, "linux/arm64")]
    [InlineData(ContainerImageFormat.Docker, ContainerTargetPlatform.AllLinux, "linux/amd64,linux/arm64")]
    public async Task BuildImageAsync_LocalImageArchiveUsesActiveContextBuilderThenDockerSave(
        ContainerImageFormat? imageFormat, ContainerTargetPlatform? targetPlatform, string? expectedPlatforms)
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: ["desktop-linux"]);
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = imageFormat,
            TargetPlatform = targetPlatform,
            RequiresLocalImageStore = true
        };

        await BuildImageAsync(runtime, options);

        var archivePath = ResourceExtensions.GetContainerImageArchivePath("out", "myapp:latest");
        string[] platformArguments = expectedPlatforms is null ? [] : ["--platform", expectedPlatforms];
        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments),
            build => Assert.Equal(
                ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest", "--builder", "desktop-linux",
                    .. platformArguments, GetNormalizedContextPath()],
                build.ArgumentList),
            save => Assert.Equal(
                $"image save --output \"{archivePath}\" \"myapp:latest\"",
                save.Arguments));
    }

    [Fact]
    public async Task BuildImageAsync_LocalMultiPlatformBuildFailurePreservesDiagnosticWithoutSaving()
    {
        string[] diagnostic =
        [
            "Multi-platform build is not supported for the docker driver.",
            "Switch to a different driver, or turn on the containerd image store, and try again.",
            "Learn more at https://docs.docker.com/go/build-multi-platform/"
        ];
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: ["desktop-linux"]);
        processRunner.EnqueueResult(exitCode: 1, error: diagnostic);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = ContainerImageFormat.Docker,
            TargetPlatform = ContainerTargetPlatform.AllLinux,
            RequiresLocalImageStore = true
        };

        var exception = await Assert.ThrowsAsync<ProcessFailedException>(() => BuildImageAsync(runtime, options));

        Assert.Equal(1, exception.ExitCode);
        Assert.Equal(diagnostic, exception.ProcessOutput);
        Assert.Equal(
            $"Docker build failed with exit code 1.{Environment.NewLine}{string.Join(Environment.NewLine, diagnostic)}",
            exception.Message);
        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments),
            build => Assert.Equal(
                ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest", "--builder", "desktop-linux",
                    "--platform", "linux/amd64,linux/arm64", GetNormalizedContextPath()],
                build.ArgumentList));
    }

    [Fact]
    public async Task BuildImageAsync_LocalImageWithoutArchiveUsesActiveContextBuilder()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: ["desktop-linux"]);
        processRunner.EnqueueResult();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            TargetPlatform = ContainerTargetPlatform.LinuxAmd64,
            RequiresLocalImageStore = true
        };

        await BuildImageAsync(runtime, options);

        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments),
            build => Assert.Equal(
                ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest", "--builder", "desktop-linux",
                    "--platform", "linux/amd64", GetNormalizedContextPath()],
                build.ArgumentList));
    }

    [Fact]
    public async Task BuildImageAsync_LocalImageWithEmptyActiveContextFails()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: [" "]);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            RequiresLocalImageStore = true
        };

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => BuildImageAsync(runtime, options));

        Assert.Equal("Docker did not report exactly one active context.", exception.Message);
        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments));
    }

    [Fact]
    public async Task BuildImageAsync_LocalImageContextDiscoveryFailureIsReported()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(exitCode: 42, error: ["context failed"]);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            RequiresLocalImageStore = true
        };

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => BuildImageAsync(runtime, options));

        Assert.Equal(
            $"Docker context discovery for 'myapp:latest' failed with exit code 42.{Environment.NewLine}context failed",
            exception.Message);
        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments));
    }

    [Theory]
    [InlineData(ContainerTargetPlatform.LinuxAmd64, "linux/amd64")]
    [InlineData(ContainerTargetPlatform.AllLinux, "linux/amd64,linux/arm64")]
    public async Task BuildImageAsync_LocalImageOciArchiveSavesDockerOciLayout(
        ContainerTargetPlatform targetPlatform, string expectedPlatforms)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = workspace.WorkspaceRoot.FullName;
        var archivePath = ResourceExtensions.GetContainerImageArchivePath(outputPath, "myapp:latest");
        var processRunner = CreateDockerSaveProcessRunner(archivePath, includeOciLayout: true);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = outputPath,
            ImageFormat = ContainerImageFormat.Oci,
            TargetPlatform = targetPlatform,
            RequiresLocalImageStore = true
        };

        await BuildImageAsync(runtime, options);

        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            context => Assert.Equal("context show", context.Arguments),
            build => Assert.Equal(
                ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest", "--builder", "desktop-linux",
                    "--platform", expectedPlatforms, GetNormalizedContextPath()],
                build.ArgumentList),
            save => Assert.Equal(
                $"image save --output \"{archivePath}\" \"myapp:latest\"",
                save.Arguments));
    }

    [Fact]
    public async Task BuildImageAsync_LocalImageOciArchiveFailsWhenDockerDoesNotWriteOciLayout()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var outputPath = workspace.WorkspaceRoot.FullName;
        var archivePath = ResourceExtensions.GetContainerImageArchivePath(outputPath, "myapp:latest");
        var processRunner = CreateDockerSaveProcessRunner(archivePath, includeOciLayout: false);
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = outputPath,
            ImageFormat = ContainerImageFormat.Oci,
            RequiresLocalImageStore = true
        };

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => BuildImageAsync(runtime, options));

        Assert.Equal(
            "Docker did not write an OCI image layout when saving 'myapp:latest'. Exporting a ContainerImageFormat.Oci archive " +
            "for container-file layering requires Docker Engine 25 or later. Upgrade Docker, use ContainerImageFormat.Docker " +
            "for this archive, or run the publish with a container runtime that can save OCI archives, such as Podman.",
            exception.Message);
        Assert.Equal(4, processRunner.ProcessSpecs.Count);
    }

    [Fact]
    public async Task BuildImageAsync_LocalImageArchiveRejectsInvalidFormat()
    {
        var processRunner = new TestProcessRunner();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            OutputPath = "out",
            ImageFormat = (ContainerImageFormat)42,
            RequiresLocalImageStore = true
        };

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => BuildImageAsync(runtime, options));

        Assert.Equal("options", exception.ParamName);
        Assert.Empty(processRunner.ProcessSpecs);
    }

    [Fact]
    public async Task BuildImageAsync_WithoutArchiveUsesDefaultBuilder()
    {
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();
        var runtime = new DockerContainerRuntime(
            NullLogger<DockerContainerRuntime>.Instance,
            processRunner);
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            ImageFormat = ContainerImageFormat.Docker
        };

        await runtime.BuildImageAsync(
            contextPath: "context",
            dockerfilePath: "Dockerfile",
            options: options,
            buildArguments: [],
            buildSecrets: [],
            stage: null,
            cancellationToken: CancellationToken.None);

        Assert.Collection(
            processRunner.ProcessSpecs,
            check => Assert.Equal("buildx version", check.Arguments),
            build => Assert.Equal(
                ["buildx", "build", "--file", "Dockerfile", "--tag", "myapp:latest",
                    "--output", "type=docker", GetNormalizedContextPath()],
                build.ArgumentList));
    }

    [Fact]
    public async Task BuildImageAsync_PreservesWhitespaceAndQuotesAsSingleArguments()
    {
        const string cacheDestination = "type=local,dest=/tmp/build cache";
        const string quotedOption = "label=name\"quoted,mode=max";
        const string buildArgValue = "value with spaces";
        const string secretPath = "/tmp/my secrets/token\".txt";
        const string stage = "final stage";
        var contextDirectory = Directory.CreateTempSubdirectory("aspire build");
        var options = new ContainerImageBuildOptions
        {
            ImageName = "myapp",
            Tag = "latest",
            AdditionalArguments = ["--cache-to", cacheDestination, "--opt", quotedOption]
        };
        var buildArguments = new Dictionary<string, string?>
        {
            ["APP_MESSAGE"] = buildArgValue
        };
        var buildSecrets = new Dictionary<string, BuildImageSecretValue>
        {
            ["npmrc"] = new BuildImageSecretValue(secretPath, BuildImageSecretType.File)
        };

        try
        {
            var dockerRunner = new TestProcessRunner();
            dockerRunner.EnqueueResult();
            var docker = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, dockerRunner);
            await docker.BuildImageAsync(
                contextDirectory.FullName,
                "Docker file",
                options,
                buildArguments,
                buildSecrets,
                stage,
                CancellationToken.None);

            // Docker Buildx parses the secret spec as CSV, so a quote in the path is doubled and the field is quoted.
            // Podman takes the same spec literally. See ContainerRuntimeBase.FormatSecretField.
            var dockerSecret = $"id=npmrc,type=file,\"src={secretPath.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
            var normalizedContext = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contextDirectory.FullName));
            var dockerArguments = AssertBuildArgumentList(
                dockerRunner.ProcessSpecs[^1],
                [
                    "buildx",
                    "build",
                    "--file",
                    "Docker file",
                    "--tag",
                    "myapp:latest",
                    "--build-arg",
                    $"APP_MESSAGE={buildArgValue}",
                    "--secret",
                    dockerSecret,
                    "--target",
                    stage,
                    "--cache-to",
                    cacheDestination,
                    "--opt",
                    quotedOption,
                    normalizedContext
                ]);

            var podmanRunner = new TestProcessRunner();
            var podman = new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, podmanRunner);
            await podman.BuildImageAsync(
                contextDirectory.FullName,
                "Docker file",
                options,
                buildArguments,
                buildSecrets,
                stage,
                CancellationToken.None);
            var podmanArguments = AssertBuildArgumentList(
                podmanRunner.ProcessSpecs[^1],
                [
                    "build",
                    "--file",
                    "Docker file",
                    "--tag",
                    "myapp:latest",
                    "--build-arg",
                    $"APP_MESSAGE={buildArgValue}",
                    "--secret",
                    $"id=npmrc,type=file,src={secretPath}",
                    "--target",
                    stage,
                    "--cache-to",
                    cacheDestination,
                    "--opt",
                    quotedOption,
                    contextDirectory.FullName
                ]);

            Assert.Equal(dockerArguments, await EchoArgumentsAsync(dockerArguments));
            Assert.Equal(podmanArguments, await EchoArgumentsAsync(podmanArguments));
        }
        finally
        {
            contextDirectory.Delete(recursive: true);
        }
    }

    private static Task BuildImageAsync(
        DockerContainerRuntime runtime,
        ContainerImageBuildOptions options)
    {
        return runtime.BuildImageAsync(
            contextPath: "context",
            dockerfilePath: "Dockerfile",
            options: options,
            buildArguments: [],
            buildSecrets: [],
            stage: null,
            cancellationToken: CancellationToken.None);
    }

    private static IReadOnlyList<string> AssertBuildArgumentList(ProcessSpec spec, IReadOnlyList<string> expected)
    {
        Assert.Null(spec.Arguments);
        Assert.Equal(expected, spec.ArgumentList);

        return spec.ArgumentList!;
    }

    private static async Task<string[]> EchoArgumentsAsync(IReadOnlyList<string> arguments)
    {
        var directory = Directory.CreateTempSubdirectory("aspire-arg-echo");
        try
        {
            // File-based apps disable reflection JSON serialization, so each argument is echoed as base64.
            var appPath = DotnetFileAppProcess.WriteApp(directory.FullName, "echo-args.cs", """
                #:sdk Microsoft.NET.Sdk
                foreach (var arg in args)
                {
                    Console.WriteLine(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(arg)));
                }
                """);
            var lines = new List<string>();
            var spec = DotnetFileAppProcess.CreateDcpProcessSpec(appPath, arguments, lines.Add);
            var (pendingProcessResult, processDisposable) = ProcessUtil.Run(spec);
            await using (processDisposable)
            {
                var result = await pendingProcessResult.WaitAsync(TimeSpan.FromMinutes(2));
                Assert.Equal(0, result.ExitCode);
            }

            return lines.Select(static line => Encoding.UTF8.GetString(Convert.FromBase64String(line))).ToArray();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string AssertAndGetBuilderName(object? argumentsValue)
    {
        var arguments = Assert.IsType<string>(argumentsValue);
        const string prefix = "buildx create --name \"";
        const string suffix = "\" --driver docker-container";
        Assert.StartsWith(prefix, arguments, StringComparison.Ordinal);
        Assert.EndsWith(suffix, arguments, StringComparison.Ordinal);
        var builderName = arguments[prefix.Length..^suffix.Length];
        Assert.StartsWith("aspire-", builderName, StringComparison.Ordinal);
        Assert.True(Guid.TryParseExact(builderName["aspire-".Length..], "N", out _));
        return builderName;
    }

    private static string GetNormalizedContextPath()
    {
        return Path.GetFullPath("context")
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static TestProcessRunner CreateDockerSaveProcessRunner(string archivePath, bool includeOciLayout)
    {
        var processRunner = new TestProcessRunner
        {
            RunCallback = spec =>
            {
                if (spec.Arguments?.StartsWith("image save", StringComparison.Ordinal) == true)
                {
                    WriteDockerSaveArchive(archivePath, includeOciLayout);
                }
            }
        };
        processRunner.EnqueueResult();
        processRunner.EnqueueResult(output: ["desktop-linux"]);
        processRunner.EnqueueResult();
        processRunner.EnqueueResult();

        return processRunner;
    }

    private static void WriteDockerSaveArchive(string archivePath, bool includeOciLayout)
    {
        // Docker Engine 25+ adds oci-layout and index.json beside the legacy Docker metadata;
        // older engines write only manifest.json and repositories.
        (string Name, string Contents)[] dockerEntries =
        [
            ("manifest.json", """[{"Config":"config.json","RepoTags":["myapp:latest"],"Layers":["layer.tar"]}]"""),
            ("repositories", """{"myapp":{"latest":"layer"}}""")
        ];
        (string Name, string Contents)[] ociEntries =
        [
            ("oci-layout", """{"imageLayoutVersion":"1.0.0"}"""),
            ("index.json", """{"schemaVersion":2,"manifests":[]}""")
        ];

        TestContainerImageArchive.WriteArchive(
            archivePath,
            "layer",
            includeOciLayout ? [.. dockerEntries, .. ociEntries] : dockerEntries);
    }
}
