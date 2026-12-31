// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREPIPELINES003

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
    [Fact]
    public async Task ComposeListServicesAsync_ResolvesDashboardBindingWhenComposeStatusIsIncomplete()
    {
        var runner = new TestProcessRunner
        {
            RunCallback = spec =>
            {
                if (spec.Arguments?.EndsWith("ps --format json", StringComparison.Ordinal) == true)
                {
                    spec.OnOutputData?.Invoke("""{"Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":8080}]}""");
                    spec.OnOutputData?.Invoke("""{"Service":"env-dashboard","Publishers":[{"TargetPort":18888,"PublishedPort":0}]}""");
                }
                else if (spec.ArgumentList is ["ps", ..])
                {
                    spec.OnOutputData?.Invoke("d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t");
                    spec.OnOutputData?.Invoke("0cc175b9c0f1\ttest-project-env-dashboard-1\tenv-dashboard\t\t");
                }
                else if (spec.ArgumentList is ["container", "inspect", ..])
                {
                    spec.OnOutputData?.Invoke("""{"Id":"d41d8cd98f00","Ports":{"80/tcp":[{"HostIp":"0.0.0.0","HostPort":"8080"}]}}""");
                    spec.OnOutputData?.Invoke("""{"Id":"0cc175b9c0f1","Ports":{"18888/tcp":[{"HostIp":"127.0.0.1","HostPort":"51325"}]}}""");
                }
            }
        };
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        Assert.Collection(services,
            web =>
            {
                Assert.Equal("web", web.Service);
                Assert.Equal(8080, Assert.Single(web.Publishers!).PublishedPort);
            },
            dashboard =>
            {
                Assert.Equal("env-dashboard", dashboard.Service);
                var port = Assert.Single(dashboard.Publishers!);
                Assert.Equal((18888, "tcp", "127.0.0.1", 51325), (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort));
            });
        Assert.Equal(3, runner.ProcessSpecs.Count);
    }

    [Fact]
    public async Task ComposeListServicesAsync_ReturnsLivePortBindingsFromDocker()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult(output:
        [
            "d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t",
            "0cc175b9c0f1\ttest-project-env-dashboard-1\tenv-dashboard\tFalse\t",
            "92eb5ffee6ae\ttest-project-web-run-1\tweb\tTrue\t0.0.0.0:51326->80/tcp"
        ]);
        runner.EnqueueResult(output:
        [
            """{"Id":"d41d8cd98f00","Ports":{"80/tcp":[{"HostIp":"0.0.0.0","HostPort":"51324"},{"HostIp":"::","HostPort":"51324"}],"53/udp":[{"HostIp":"127.0.0.1","HostPort":"5533"}],"443/tcp":null}}""",
            """{"Id":"0cc175b9c0f1","Ports":{"18888/tcp":[{"HostIp":"::1","HostPort":"51325"}]}}"""
        ]);
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output", ComposeFilePath = "output/docker-compose.yaml" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        Assert.Collection(services,
            web =>
            {
                Assert.Equal("web", web.Service);
                Assert.NotNull(web.Publishers);
                Assert.Equal(
                    [(80, "tcp", "0.0.0.0", 51324), (80, "tcp", "::", 51324), (53, "udp", "127.0.0.1", 5533)],
                    web.Publishers.Select(p => (p.TargetPort, p.Protocol, p.HostAddress, p.PublishedPort)));
            },
            dashboard =>
            {
                Assert.Equal("env-dashboard", dashboard.Service);
                var port = Assert.Single(dashboard.Publishers!);
                Assert.Equal((18888, "tcp", "::1", 51325), (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort));
            });
        var specs = runner.ProcessSpecs;
        Assert.Equal(3, specs.Count);
        Assert.Equal("docker", specs[1].ExecutablePath);
        Assert.Equal(["ps", "--filter", "label=com.docker.compose.project=test-project", "--no-trunc", "--format",
            "{{.ID}}\t{{.Names}}\t{{.Label \"com.docker.compose.service\"}}\t{{.Label \"com.docker.compose.oneoff\"}}\t{{.Ports}}"], specs[1].ArgumentList);
        Assert.Equal("output", specs[1].WorkingDirectory);
        Assert.Equal("docker", specs[2].ExecutablePath);
        Assert.Equal("output", specs[2].WorkingDirectory);
        Assert.Equal(["container", "inspect", "--format"], specs[2].ArgumentList!.Take(3));
        Assert.Equal(["--", "d41d8cd98f00", "0cc175b9c0f1"], specs[2].ArgumentList!.TakeLast(3));
    }

    [Fact]
    public async Task ComposeListServicesAsync_DoesNotInspectWhenNoContainersAreRunning()
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult();
        runner.EnqueueResult();
        runner.EnqueueResult();
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        Assert.Empty(services);
        Assert.Equal(4, runner.ProcessSpecs.Count);
        Assert.Equal("compose --project-name \"test-project\" ps --format json", runner.ProcessSpecs[^1].Arguments);
    }

    [Theory]
    [InlineData(1, "", false, "127.0.0.1")]
    [InlineData(0, "not JSON", false, "127.0.0.1")]
    [InlineData(0, """{"Id":"0cc175b9c0f1b6a831c399e269772661","Ports":null}""", true, "127.0.0.1")]
    [InlineData(0, """{"Id":"0cc175b9c0f1b6a831c399e269772661","Ports":{"18888/tcp":[{"HostIp":"127.0.0.1"}]}}""", true, "127.0.0.1")]
    [InlineData(0, """{"Id":"0cc175b9c0f1b6a831c399e269772661","Ports":{"18888/tcp":[{"HostPort":"51325"}]}}""", true, "192.0.2.10")]
    public async Task ComposeListServicesAsync_UsesComposeToFillIncompleteDockerInspection(int inspectExitCode, string dashboardInspection, bool useLegacyStatus, string dashboardHost)
    {
        string[] running =
        [
            "d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t",
            "0cc175b9c0f1b6a831c399e269772661\ttest-project-env-dashboard-2\tenv-dashboard\tFalse\t",
            "92eb5ffee6ae\ttest-project-utility-run-1\tutility\tTrue\t",
            "4a8a08f09d37\ttest-project-env-dashboard-1\tenv-dashboard\tFalse\t"
        ];
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult(output: running);
        runner.EnqueueResult(exitCode: inspectExitCode, output:
        [
            """{"Id":"d41d8cd98f00","Ports":{"80/tcp":[{"HostIp":"0.0.0.0","HostPort":"8080"}]}}""",
            """{"Id":"4a8a08f09d37","Ports":{}}""",
            dashboardInspection
        ]);
        runner.EnqueueResult();
        runner.EnqueueResult(output:
        [
            """{"ID":"d41d8cd98f00","Service":"web","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":8081,"Protocol":"tcp"}]}""",
            useLegacyStatus
                ? $$"""{"Name":"test-project-env-dashboard-2","Service":"env-dashboard","Publishers":[{"URL":"{{dashboardHost}}","TargetPort":18888,"PublishedPort":51325,"Protocol":"tcp"}]}"""
                : $$"""{"ID":"0cc175b9c0f1","Service":"env-dashboard","Publishers":[{"URL":"{{dashboardHost}}","TargetPort":18888,"PublishedPort":51325,"Protocol":"tcp"}]}""",
            """{"Name":"test-project-env-dashboard-1","Service":"env-dashboard","Publishers":[{"URL":"0.0.0.0","TargetPort":18888,"PublishedPort":51327,"Protocol":"tcp"}]}""",
            useLegacyStatus
                ? """{"Service":"utility","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":51326,"Protocol":"tcp"}]}"""
                : """{"ID":"92eb5ffee6ae","Service":"utility","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":51326,"Protocol":"tcp"}]}"""
        ]);
        runner.EnqueueResult(output: running);
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        Assert.Collection(services,
            web =>
            {
                Assert.Equal("web", web.Service);
                var port = Assert.Single(web.Publishers!);
                Assert.Equal((80, "tcp", "0.0.0.0", 8080), (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort));
            },
            unpublishedDashboard =>
            {
                Assert.Equal("env-dashboard", unpublishedDashboard.Service);
                Assert.Empty(unpublishedDashboard.Publishers!);
            },
            dashboard =>
            {
                Assert.Equal("env-dashboard", dashboard.Service);
                var port = Assert.Single(dashboard.Publishers!);
                Assert.Equal((18888, "tcp", dashboardHost, 51325), (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort));
            });
    }

    [Theory]
    [InlineData("0.0.0.0:51326->80/tcp", """{"ID":"92eb5ffee6ae","Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":51326}]}""", true, true)]
    [InlineData("0.0.0.0:51326->80/tcp", """{"Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":51326}]}""", true, true)]
    [InlineData("0.0.0.0:51326->80/tcp", """{"Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":51326}]}""", false, true)]
    [InlineData("0.0.0.0:51326->80/tcp", """{"Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":51326}]}""", true, false)]
    [InlineData("80/tcp", """{"Service":"web","Publishers":[]}""", true, true)]
    [InlineData("", """{"Service":"web","Publishers":[]}""", true, true)]
    public async Task ComposeListServicesAsync_PreservesAnonymousServiceBindingAlongsideOneOff(string oneOffPorts, string oneOffStatus, bool oneOffBeforeStatus, bool oneOffAfterStatus)
    {
        string[] running =
        [
            "d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t",
            $"92eb5ffee6ae\ttest-project-web-run-1\tweb\tTrue\t{oneOffPorts}"
        ];
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult(output: oneOffBeforeStatus ? running : running[..1]);
        runner.EnqueueResult(output: ["""{"Id":"d41d8cd98f00","Ports":null}"""]);
        runner.EnqueueResult();
        runner.EnqueueResult(output:
        [
            """{"Service":"web","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":8080,"Protocol":"tcp"}]}""",
            oneOffStatus
        ]);
        runner.EnqueueResult(output: oneOffAfterStatus ? running : running[..1]);
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        var web = Assert.Single(services);
        Assert.Equal("web", web.Service);
        var port = Assert.Single(web.Publishers!);
        Assert.Equal((80, "tcp", "0.0.0.0", 8080), (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0.0.0.0:9000->80/tcp")]
    public async Task ComposeListServicesAsync_UsesRefreshedBindingsWhenComposeRejectsJson(string originalPublishedPorts)
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult(output:
        [
            $"d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t{originalPublishedPorts}",
            "4a8a08f09d37\ttest-project-web-2\tweb\tFalse\t0.0.0.0:9001->80/tcp",
            "0cc175b9c0f1\ttest-project-worker-1\tworker\tFalse\t"
        ]);
        runner.EnqueueResult(exitCode: 1, output: ["""{"Id":"4a8a08f09d37","Ports":{"80/tcp":[{"HostIp":"0.0.0.0","HostPort":"9001"}]}}"""]);
        runner.EnqueueResult();
        runner.EnqueueResult(exitCode: 1, error: ["unknown flag: --format"]);
        runner.EnqueueResult(output:
        [
            "92eb5ffee6ae\ttest-project-web-1\tweb\tFalse\t0.0.0.0:8080-8081->80-81/tcp, [::]:8080->80/tcp, 443/tcp",
            "0cc175b9c0f1\ttest-project-worker-1\tworker\tFalse\t"
        ]);
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        var web = Assert.Single(services);
        Assert.Equal("web", web.Service);
        Assert.Equal(
            [(80, "tcp", "0.0.0.0", 8080), (81, "tcp", "0.0.0.0", 8081), (80, "tcp", "::", 8080)],
            web.Publishers!.Select(port => (port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort)));
        Assert.Equal("compose --project-name \"test-project\" ps --format json", runner.ProcessSpecs[^2].Arguments);
    }

    [Fact]
    public async Task ComposeListServicesAsync_PreservesDistinctAnonymousReplicaBinding()
    {
        string[] running =
        [
            "d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t",
            "0cc175b9c0f1\ttest-project-web-2\tweb\tFalse\t"
        ];
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        runner.EnqueueResult(output: running);
        runner.EnqueueResult(output:
        [
            """{"Id":"d41d8cd98f00","Ports":{"80/udp":[{"HostIp":"0.0.0.0","HostPort":"8080"}]}}""",
            """{"Id":"0cc175b9c0f1","Ports":null}"""
        ]);
        runner.EnqueueResult();
        runner.EnqueueResult(output:
        [
            """{"Service":"web","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":8080,"Protocol":"udp"}]}""",
            """{"Service":"web","Publishers":[{"URL":"0.0.0.0","TargetPort":80,"PublishedPort":8080}]}"""
        ]);
        runner.EnqueueResult(output: running);
        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        Assert.Equal(
            [("web", 80, "udp", "0.0.0.0", 8080), ("web", 80, null, "0.0.0.0", 8080)],
            services.SelectMany(service => service.Publishers!.Select(port =>
                (service.Service, port.TargetPort, port.Protocol, port.HostAddress, port.PublishedPort))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeListServicesAsync_UsesComposeWhenDockerDiscoveryFails(bool invalidInspectOutput)
    {
        var runner = new TestProcessRunner();
        runner.EnqueueResult();
        string[] running = ["d41d8cd98f00\ttest-project-web-1\tweb\tFalse\t"];
        if (invalidInspectOutput)
        {
            runner.EnqueueResult(output: running);
            runner.EnqueueResult(output: ["not JSON"]);
        }
        else
        {
            runner.EnqueueResult(exitCode: 1);
        }
        runner.EnqueueResult();
        runner.EnqueueResult(output: ["""{"Service":"web","Publishers":[{"TargetPort":80,"PublishedPort":8080}]}"""]);
        if (invalidInspectOutput)
        {
            runner.EnqueueResult(output: running);
        }

        var runtime = new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner);
        var context = new ComposeOperationContext { ProjectName = "test-project", WorkingDirectory = "output", ComposeFilePath = "output/docker-compose.yaml" };

        var services = await runtime.ComposeListServicesAsync(context, TestContext.Current.CancellationToken);

        Assert.NotNull(services);
        var web = Assert.Single(services);
        Assert.Equal("web", web.Service);
        Assert.Equal(8080, Assert.Single(web.Publishers!).PublishedPort);
        var specs = runner.ProcessSpecs;
        Assert.Equal(invalidInspectOutput ? 6 : 4, specs.Count);
        Assert.Equal("compose -f \"output/docker-compose.yaml\" --project-name \"test-project\" ps --format json", specs[invalidInspectOutput ? ^2 : ^1].Arguments);
    }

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
