// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONNECT001 // Connect command APIs are experimental.
#pragma warning disable ASPIRECONTAINERRUNTIME001 // The connect command uses the configured container runtime.

using Aspire.Hosting.Publishing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Backchannel;

public class ConnectCommandLineResolverTests
{
    [Fact]
    public async Task ResolvesContainerCommandWithRuntimeContainerNameAndForwardedArguments()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 15432));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.Create($"PASSWORD=\"$DB_PASSWORD\" exec client --port {container.GetEndpoint("tcp").Property(EndpointProperty.TargetPort)} --label 'it''s'"),
            append: "<query>",
            note: "A note.");

        var connect = await ResolveAsync(container.Resource, "db-abcdefgh", "podman");

        Assert.NotNull(connect);
        // Single quotes in the script are closed, escaped, and reopened for the host shell.
        Assert.Equal("""podman exec -i db-abcdefgh sh -c 'PASSWORD="$DB_PASSWORD" exec client --port 5432 --label '\''it'\'''\''s'\'' "$@"' sh""", connect.Command);
        Assert.Equal(ResourceSnapshotConnect.RunsInContainer, connect.Runs);
        Assert.Equal("client", connect.Tool);
        Assert.Equal("<query>", connect.Append);
        Assert.Equal("A note.", connect.Note);
    }

    [Fact]
    public async Task ResolvesHostCommandWithPublishedPort()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 14222));
        container.WithConnectCommandLine(
            "nats",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"nats --server nats://localhost:{container.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        var connect = await ResolveAsync(container.Resource, "nats-abcdefgh", "docker");

        Assert.NotNull(connect);
        Assert.Equal("nats --server nats://localhost:14222", connect.Command);
        Assert.Equal(ResourceSnapshotConnect.RunsOnHost, connect.Runs);
        Assert.Null(connect.Append);
        Assert.Null(connect.Note);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OmitsCommandThatReferencesParameters(bool secret)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var password = builder.AddParameter("password", "p@ssw0rd", secret: secret);
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"client --password {password}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsCommandThatReferencesParametersInConditionalBranch()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var password = builder.AddParameter("password", "p@ssw0rd", secret: true);
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 15432));
        var tlsEnabled = container.GetEndpoint("tcp").Property(EndpointProperty.TlsEnabled);
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.CreateConditional(tlsEnabled, bool.TrueString, ReferenceExpression.Create($"client --password {password}"), ReferenceExpression.Create($"client")));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsCommandUntilEndpointIsAllocated()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats").WithEndpoint(targetPort: 4222, name: "tcp");
        container.WithConnectCommandLine(
            "nats",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"nats --server nats://localhost:{container.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        // Resolving an unallocated endpoint would wait for allocation, so the command must be omitted promptly.
        Assert.Null(await ResolveAsync(container.Resource, "nats-abcdefgh", "docker").DefaultTimeout());

        container.WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 14222));

        var connect = await ResolveAsync(container.Resource, "nats-abcdefgh", "docker");
        Assert.Equal("nats --server nats://localhost:14222", connect?.Command);
    }

    [Fact]
    public async Task OmitsCommandWhenEndpointAllocationFaulted()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = null);
        container.WithConnectCommandLine(
            "nats",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"nats --server nats://localhost:{container.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        Assert.Null(await ResolveAsync(container.Resource, "nats-abcdefgh", "docker").DefaultTimeout());
    }

    [Fact]
    public async Task OmitsContainerCommandForResourceThatIsNotAContainer()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var executable = builder.AddExecutable("tool", "tool", ".")
            .WithConnectCommandLine("tool", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec tool"));

        Assert.Null(await ResolveAsync(executable.Resource, "tool-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsContainerCommandWhenContainerRuntimeCannotBeResolved()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        var connect = await ConnectCommandLineResolver.ResolveAsync(
            container.Resource,
            "db-abcdefgh",
            _ => Task.FromException<string>(new InvalidOperationException("No service for type 'IContainerRuntime' has been registered.")),
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Null(connect);
    }

    [Fact]
    public async Task OmitsCommandThatReferencesAnotherResourcesEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var other = builder.AddContainer("other", "image")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 14222));
        var container = builder.AddContainer("client", "image")
            .WithConnectCommandLine(
                "nats",
                ConnectCommandLineLocation.Host,
                ReferenceExpression.Create($"nats --server nats://localhost:{other.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        // Only the owner's snapshots re-resolve the command, so another resource's endpoint could go stale.
        Assert.Null(await ResolveAsync(container.Resource, "client-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsCommandThatReferencesUndefinedEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image");
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"client --port {container.GetEndpoint("missing").Property(EndpointProperty.Port)}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsCommandThatReferencesTargetPortThatIsNotFixed()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 15432, targetPortExpression: """{{- portForServing "db-abcdefgh" -}}"""));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.Create($"exec client --port {container.GetEndpoint("tcp").Property(EndpointProperty.TargetPort)}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Theory]
    [InlineData(EndpointProperty.BrowserOrigins)]
    [InlineData(EndpointProperty.PrimaryBrowserOrigin)]
    public async Task OmitsCommandThatReferencesBrowserOrigins(EndpointProperty property)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "localhost", 18080));
        container.WithConnectCommandLine(
            "curl",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"curl {container.GetEndpoint("http").Property(property)}"));

        // The browser URLs snapshot is never set here, so resolving the property would wait indefinitely.
        Assert.Null(await ResolveAsync(container.Resource, "web-abcdefgh", "docker").DefaultTimeout());
    }

    [Theory]
    [InlineData(ConnectCommandLineLocation.Host)]
    [InlineData(ConnectCommandLineLocation.Container)]
    public async Task OmitsCommandThatReferencesEndpointOnAnotherNetwork(ConnectCommandLineLocation location)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e =>
            {
                e.AllocatedEndpoint = new(e, "localhost", 14222);
                e.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(
                    KnownNetworkIdentifiers.DefaultAspireContainerNetwork,
                    new(e, "nats.dev.internal", 4222, EndpointBindingMode.SingleAddress, networkId: KnownNetworkIdentifiers.DefaultAspireContainerNetwork));
            });
        var endpoint = container.GetEndpoint("tcp", KnownNetworkIdentifiers.DefaultAspireContainerNetwork);
        container.WithConnectCommandLine(
            "nats",
            location,
            ReferenceExpression.Create($"nats --server nats://{endpoint.Property(EndpointProperty.Host)}:{endpoint.Property(EndpointProperty.Port)}"));

        // The container-network address and port are not reachable from the host.
        Assert.Null(await ResolveAsync(container.Resource, "nats-abcdefgh", "docker").DefaultTimeout());
    }

    [Fact]
    public async Task RetriesContainerRuntimeDetectionCancelledByAnotherCaller()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));
        var attempts = 0;

        var connect = await ConnectCommandLineResolver.ResolveAsync(
            container.Resource,
            "db-abcdefgh",
            _ => ++attempts == 1 ? Task.FromCanceled<string>(new CancellationToken(canceled: true)) : Task.FromResult("docker"),
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal("docker exec -i db-abcdefgh sh -c 'exec client \"$@\"' sh", connect?.Command);
    }

    [Fact]
    public async Task OmitsContainerCommandWhenRuntimeDetectionIsRepeatedlyCancelledByAnotherCaller()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));
        var attempts = 0;

        var connect = await ConnectCommandLineResolver.ResolveAsync(
            container.Resource,
            "db-abcdefgh",
            _ =>
            {
                attempts++;
                return Task.FromCanceled<string>(new CancellationToken(canceled: true));
            },
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Null(connect);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task PropagatesCallerCancellationDuringContainerRuntimeDetection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectCommandLineResolver.ResolveAsync(
            container.Resource,
            "db-abcdefgh",
            ct =>
            {
                attempts++;
                cts.Cancel();
                return Task.FromCanceled<string>(ct);
            },
            NullLogger.Instance,
            cts.Token));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task PropagatesCallerCancellationWhileAwaitingSharedContainerRuntimeDetection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));
        using var cts = new CancellationTokenSource();

        // The shared probe was started by another caller, so it never observes this request's token.
        var sharedProbe = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectCommandLineResolver.ResolveAsync(
            container.Resource,
            "db-abcdefgh",
            _ =>
            {
                cts.Cancel();
                return sharedProbe.Task;
            },
            NullLogger.Instance,
            cts.Token)).DefaultTimeout();
    }

    [Theory]
    [InlineData("db;touch x")]
    [InlineData("db $(id)")]
    [InlineData("-db")]
    [InlineData("db\n")]
    public async Task OmitsContainerCommandWhenContainerNameIsNotAValidContainerName(string containerName)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        Assert.Null(await ResolveAsync(container.Resource, containerName, "docker"));
    }

    [Theory]
    [InlineData("my runtime")]
    [InlineData("nerdctl")]
    public async Task OmitsContainerCommandWhenContainerRuntimeIsNotBuiltIn(string runtime)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", runtime));
    }

    [Fact]
    public async Task UsesWslcAsContainerRuntimeExecutable()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        var connect = await ResolveAsync(container.Resource, "db-abcdefgh", "wslc");

        Assert.NotNull(connect);
        Assert.StartsWith("wslc exec -i db-abcdefgh ", connect.Command);
    }

    // WslcContainerRuntime throws when constructed on any other OS.
    public static TheoryData<string> BuiltInContainerRuntimes => OperatingSystem.IsWindows()
        ? new() { KnownContainerRuntimes.Docker, KnownContainerRuntimes.Podman, KnownContainerRuntimes.Wslc }
        : new() { KnownContainerRuntimes.Docker, KnownContainerRuntimes.Podman };

    [Theory]
    [MemberData(nameof(BuiltInContainerRuntimes))]
    public async Task ContainerRuntimeCommandIsTheRuntimeExecutable(string runtimeName)
    {
        var runner = new TestProcessRunner();
        IContainerRuntime runtime = runtimeName switch
        {
            KnownContainerRuntimes.Docker => new DockerContainerRuntime(NullLogger<DockerContainerRuntime>.Instance, runner),
            KnownContainerRuntimes.Podman => new PodmanContainerRuntime(NullLogger<PodmanContainerRuntime>.Instance, runner),
            KnownContainerRuntimes.Wslc => new WslcContainerRuntime(NullLogger<WslcContainerRuntime>.Instance, runner),
            _ => throw new ArgumentOutOfRangeException(nameof(runtimeName))
        };

        // The executable is protected on ContainerRuntimeBase, so read it from the process the runtime starts.
        await runtime.CheckIfRunningAsync(TestContext.Current.CancellationToken);
        var executable = runner.ProcessSpecs[0].ExecutablePath;

        Assert.Equal(runtimeName, executable);
        Assert.Equal(executable, ConnectCommandLineResolver.GetContainerRuntimeCommand(runtime));
    }

    [Fact]
    public async Task ReturnsNullWithoutAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image");

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Fact]
    public void WithConnectCommandLineReplacesPreviousCommand()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("first", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec first"))
            .WithConnectCommandLine("second", ConnectCommandLineLocation.Host, ReferenceExpression.Create($"second"));

        var annotation = Assert.Single(container.Resource.Annotations.OfType<ConnectCommandLineAnnotation>());
        Assert.Equal("second", annotation.Tool);
        Assert.Equal(ConnectCommandLineLocation.Host, annotation.Location);
    }

    [Theory]
    [InlineData("localhost$(touch x)")]
    [InlineData("localhost;touch x")]
    [InlineData("local host")]
    [InlineData("localhost\n")]
    public async Task OmitsHostCommandWhenEndpointValueIsNotShellSafe(string host)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, host, 14222));
        container.WithConnectCommandLine(
            "nats",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"nats --server nats://{container.GetEndpoint("tcp").Property(EndpointProperty.Host)}:{container.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        Assert.Null(await ResolveAsync(container.Resource, "nats-abcdefgh", "docker"));
    }

    [Fact]
    public async Task OmitsContainerCommandWhenEndpointValueIsNotShellSafe()
    {
        // The inner `sh -c` parses the script again, so an unsafe value is as dangerous inside the container.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost$(touch x)", 15432));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.Create($"exec client --host {container.GetEndpoint("tcp").Property(EndpointProperty.Host)}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("host.docker.internal")]
    public async Task ResolvesHostCommandWithShellSafeEndpointValue(string host)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, host, 18080));
        container.WithConnectCommandLine(
            "curl",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"curl -sS {container.GetEndpoint("http")}/"));

        var connect = await ResolveAsync(container.Resource, "web-abcdefgh", "docker");

        Assert.NotNull(connect);
        Assert.Equal($"curl -sS http://{host}:18080/", connect.Command);
    }

    [Fact]
    public async Task OmitsCommandReferencingDerivedEndpointExpression()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 15432));
        var derived = new DerivedEndpointReferenceExpression(container.GetEndpoint("tcp"), EndpointProperty.Port);
        container.WithConnectCommandLine("client", ConnectCommandLineLocation.Host, ReferenceExpression.Create($"client --port {derived}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    private static Task<ResourceSnapshotConnect?> ResolveAsync(IResource resource, string resourceId, string runtime)
        => ConnectCommandLineResolver.ResolveAsync(
            resource,
            resourceId,
            _ => Task.FromResult(runtime),
            NullLogger.Instance,
            CancellationToken.None);

    // Stands in for any subclass of the unsealed EndpointReferenceExpression, which the resolver must not trust.
    private sealed class DerivedEndpointReferenceExpression(EndpointReference endpointReference, EndpointProperty property)
        : EndpointReferenceExpression(endpointReference, property);
}
