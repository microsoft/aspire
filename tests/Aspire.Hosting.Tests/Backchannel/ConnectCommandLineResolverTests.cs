// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONNECT001 // Connect command APIs are experimental.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Utils;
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

    [Theory]
    [InlineData("db;touch x")]
    [InlineData("db $(id)")]
    [InlineData("-db")]
    [InlineData("db\n")]
    public async Task OmitsContainerCommandWhenContainerIdIsNotShellSafe(string containerId)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        Assert.Null(await ResolveAsync(container.Resource, containerId, "docker"));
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
    // Square brackets are glob characters: with a file named "1" in the working directory, sh expands [::1] to 1.
    [InlineData("[::1]")]
    // A leading "-" would make the client read the value as an option.
    [InlineData("-oProxyCommand")]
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

    [Theory]
    [InlineData("localhost$(touch x)")]
    [InlineData("[::1]")]
    public async Task OmitsContainerCommandWhenEndpointValueIsNotShellSafe(string host)
    {
        // The inner `sh -c` parses the script again, so an unsafe value is as dangerous inside the container.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, host, 15432));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.Create($"exec client --host {container.GetEndpoint("tcp").Property(EndpointProperty.Host)}"));

        Assert.Null(await ResolveAsync(container.Resource, "db-abcdefgh", "docker"));
    }

    [Theory]
    [InlineData(ConnectCommandLineLocation.Host)]
    [InlineData(ConnectCommandLineLocation.Container)]
    public async Task NeverShowsAnUncheckedEndpointValueWhenTheEndpointIsReallocated(ConnectCommandLineLocation location)
    {
        // Reallocate the endpoint continuously while resolving, so that some changes land between any two reads of it.
        // Each result must come from the value that was checked: the safe host, or no command at all. The allowed value
        // types have no hook to change an allocation at an exact point, so this cannot be a single deterministic step,
        // but it can only fail when an unchecked value is shown.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithEndpoint(targetPort: 5432, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 15432));
        var endpoint = container.Resource.Annotations.OfType<EndpointAnnotation>().Single();
        container.WithConnectCommandLine(
            "client",
            location,
            ReferenceExpression.Create($"exec client --host {container.GetEndpoint("tcp").Property(EndpointProperty.Host)}"));
        var expected = (await ResolveAsync(container.Resource, "db-abcdefgh", "docker"))?.Command;
        Assert.NotNull(expected);

        var safe = new AllocatedEndpoint(endpoint, "localhost", 15432);
        var notSafe = new AllocatedEndpoint(endpoint, "localhost$(touch x)", 15432);
        using var stop = new CancellationTokenSource();
        var reallocate = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                endpoint.AllocatedEndpoint = notSafe;
                endpoint.AllocatedEndpoint = safe;
            }
        });

        try
        {
            for (var i = 0; i < 50_000; i++)
            {
                var connect = await ResolveAsync(container.Resource, "db-abcdefgh", "docker");
                if (connect is not null)
                {
                    Assert.Equal(expected, connect.Command);
                }
            }
        }
        finally
        {
            stop.Cancel();
            await reallocate.DefaultTimeout();
        }
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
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

    // Aspire writes an allocated IPv6 address without brackets, so the endpoint URL would be http://::1:18080, which
    // curl rejects. Unquoted, the brackets are escaped because they are glob characters.
    [Theory]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("fd00::1:2")]
    public async Task BracketsIPv6AddressInUnquotedHostCommandUrl(string host)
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
        var address = host.Trim('[', ']');
        Assert.Equal($@"curl -sS http://\[{address}\]:18080/", connect.Command);
    }

    [Fact]
    public async Task BracketsIPv6AddressWithoutEscapesInsideQuotes()
    {
        // Inside quotes the shell does not glob and a backslash would stay in the URL. The nested expression starts
        // inside the outer single quotes, as the Azurite connection string does.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "::1", 18080));
        var endpoint = container.GetEndpoint("http");
        var nested = ReferenceExpression.Create($"BlobEndpoint={endpoint}/account;");
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"env CONNECTION='{nested}' client --url \"{endpoint}\" --server {endpoint.Property(EndpointProperty.HostAndPort)} --host {endpoint.Property(EndpointProperty.Host)}"));

        var connect = await ResolveAsync(container.Resource, "web-abcdefgh", "docker");

        Assert.NotNull(connect);
        Assert.Equal(
            @"env CONNECTION='BlobEndpoint=http://[::1]:18080/account;' client --url ""http://[::1]:18080"" --server \[::1\]:18080 --host ::1",
            connect.Command);
    }

    [Fact]
    public async Task BracketsIPv6AddressInContainerScriptForTheContainerShell()
    {
        // The container's `sh -c` parses the script, so the escapes are written for it and then single-quoted for the host.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "::1", 18080));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Container,
            ReferenceExpression.Create($"exec client --url {container.GetEndpoint("http")}"));

        var connect = await ResolveAsync(container.Resource, "3f9c2a6b1d4e", "docker");

        Assert.NotNull(connect);
        Assert.Equal(@"docker exec -i 3f9c2a6b1d4e sh -c 'exec client --url http://\[::1\]:18080 ""$@""' sh", connect.Command);
    }

    [Theory]
    [InlineData("::1$(id)")]
    [InlineData("[::1;id]")]
    [InlineData("[name]")]
    public async Task OmitsHostCommandWhenIPv6UrlIsNotShellSafe(string host)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, host, 18080));
        container.WithConnectCommandLine(
            "curl",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"curl -sS {container.GetEndpoint("http")}/"));

        Assert.Null(await ResolveAsync(container.Resource, "web-abcdefgh", "docker"));
    }

    [Fact]
    public async Task TracksQuotesOpenedByAPrecedingNestedExpression()
    {
        // The quote opens in the nested expression's text and closes in the outer format, so the endpoint between them
        // is single-quoted even though the outer format shows no quote before it.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "::1", 18080));
        var prefix = ReferenceExpression.Create($"env URL='");
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"{prefix}{container.GetEndpoint("http")}/' client"));

        var connect = await ResolveAsync(container.Resource, "web-abcdefgh", "docker");

        Assert.NotNull(connect);
        Assert.Equal("env URL='http://[::1]:18080/' client", connect.Command);
    }

    [Fact]
    public async Task IgnoresQuotesInShellComments()
    {
        // The apostrophe is in a comment, so the shell does not open a quote there and the endpoint is single-quoted
        // by the quotes around it.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithHttpEndpoint(targetPort: 80, name: "http")
            .WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "::1", 18080));
        container.WithConnectCommandLine(
            "curl",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"# resource's client\ncurl '{container.GetEndpoint("http")}'"));

        var connect = await ResolveAsync(container.Resource, "web-abcdefgh", "docker");

        Assert.NotNull(connect);
        Assert.Equal("# resource's client\ncurl 'http://[::1]:18080'", connect.Command);
    }

    [Theory]
    [InlineData(@"--password 's3'\''cret' ""x\""y"" a\ b", @"--password s3'cret x""y a b")]
    [InlineData(@"""a\b $x""", @"a\b $x")]
    [InlineData(@"docker exec -i id sh -c 'exec client --password '\''s3'\''\'\'''\''cret'\'' ""$@""' sh", @"docker exec -i id sh -c exec client --password 's3'\''cret' ""$@"" sh")]
    [InlineData("s3\\\ncret \"s3\\\ncret\" 's3\\\ncret'", "s3cret s3cret s3\\\ncret")]
    [InlineData("# client's local tool\nexec printf %s s3\\'cret-value", "# client's local tool\nexec printf %s s3'cret-value")]
    [InlineData("a#b's c' d", "a#bs c d")]
    public void RemovesShellQuotes(string value, string expected)
    {
        Assert.Equal(expected, ConnectCommandLineResolver.RemoveShellQuotes(value));
    }

    [Theory]
    [InlineData("\"$(printf label)\"")]
    [InlineData("a `b` c")]
    [InlineData("${HOME}")]
    [InlineData("cat <<EOF")]
    public void ReturnsNullForShellSyntaxQuoteRemovalDoesNotModel(string value)
    {
        Assert.Null(ConnectCommandLineResolver.RemoveShellQuotes(value));
    }

    [Theory]
    [InlineData("::1", null)]
    [InlineData("localhost", "client --server \"$(printf %s localhost:18080)\"")]
    public async Task OmitsIPv6ValueInsideCommandSubstitution(string host, string? expected)
    {
        // The body of "$(...)" is parsed unquoted, so plain brackets would glob there: with a file named "1" in the
        // working directory, [::1]:18080 would become 1:18080. The scanner does not model the substitution, so an IPv6
        // value is rejected there, while a value without brackets is safe anywhere.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("web", "image")
            .WithEndpoint(targetPort: 80, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, host, 18080));
        container.WithConnectCommandLine(
            "client",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"client --server \"$(printf %s {container.GetEndpoint("tcp").Property(EndpointProperty.HostAndPort)})\""));

        var connect = await ResolveAsync(container.Resource, "web-abcdefgh", "docker");

        Assert.Equal(expected, connect?.Command);
    }

    [Theory]
    [InlineData("a ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("a \"", nameof(ShellQuoteState.DoubleQuoted))]
    [InlineData("a \"it's ", nameof(ShellQuoteState.DoubleQuoted))]
    [InlineData("a '\"' ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a \\' ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a \"\\\"\" ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("x # it's", nameof(ShellQuoteState.Comment))]
    [InlineData("x # it's\n", nameof(ShellQuoteState.Unquoted))]
    [InlineData("# resource's client\nexec curl '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("x;# it's", nameof(ShellQuoteState.Comment))]
    [InlineData("echo a#b'", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("echo '#' '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("client --server \"$(printf %s ", nameof(ShellQuoteState.Unknown))]
    [InlineData("client --server $(printf %s ", nameof(ShellQuoteState.Unknown))]
    [InlineData("client --server \"`printf %s ", nameof(ShellQuoteState.Unknown))]
    [InlineData("client --server ${HOST:-", nameof(ShellQuoteState.Unknown))]
    [InlineData("cat <<EOF\n", nameof(ShellQuoteState.Unknown))]
    [InlineData("client $(x) '", nameof(ShellQuoteState.Unknown))]
    [InlineData("a \"$HOME\" '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("a '$(x)' ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a \\$(x) ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a < in '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("[ -n \"$VALKEY_PASSWORD\" ] && export VALKEYCLI_AUTH=\"$VALKEY_PASSWORD\"; exec valkey-cli -h ", nameof(ShellQuoteState.Unquoted))]
    [InlineData("a \\\n# it's", nameof(ShellQuoteState.Comment))]
    [InlineData("a$\\\n(x) ", nameof(ShellQuoteState.Unknown))]
    [InlineData("echo $'x", nameof(ShellQuoteState.Unknown))]
    [InlineData("echo $\"x", nameof(ShellQuoteState.Unknown))]
    [InlineData("echo \"$'\" '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("echo \"$\" '", nameof(ShellQuoteState.SingleQuoted))]
    [InlineData("echo a\\b '", nameof(ShellQuoteState.SingleQuoted))]
    public void TracksTheShellQuoteState(string text, string expected)
    {
        // The enum is internal, so the theory takes its name: a public test method cannot have an internal parameter type.
        Assert.Equal(Enum.Parse<ShellQuoteState>(expected), ShellScanState.CommandStart.Advance(text).Quote);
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

    [Fact]
    public async Task UsesTheRunningContainerIdRatherThanTheResourceName()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        var connect = await ResolveAsync(container.Resource, "3f9c2a6b1d4e", "docker");

        Assert.NotNull(connect);
        Assert.Equal("docker exec -i 3f9c2a6b1d4e sh -c 'exec client \"$@\"' sh", connect.Command);
    }

    [Theory]
    [InlineData("Starting", "3f9c2a6b1d4e")]
    [InlineData("Exited", "3f9c2a6b1d4e")]
    [InlineData("Running", null)]
    [InlineData("Running", "")]
    public async Task OmitsContainerCommandUntilTheContainerRunsWithAnId(string state, string? containerId)
    {
        // Before Aspire creates the container, or after it stops, its intended name can belong to an unrelated
        // container, so the command waits for the running container's ID.
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        Assert.Null(await ResolveAsync(container.Resource, CreateSnapshot(state, containerId), "docker"));
    }

    [Fact]
    public async Task OmitsContainerCommandUntilTheContainerRuntimeIsKnown()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        Assert.Null(await ResolveAsync(container.Resource, "3f9c2a6b1d4e", runtime: null));
    }

    [Fact]
    public async Task ResolvesHostCommandWithoutARunningContainerOrRuntime()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("nats", "nats")
            .WithEndpoint(targetPort: 4222, name: "tcp")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new(e, "localhost", 14222));
        container.WithConnectCommandLine(
            "nats",
            ConnectCommandLineLocation.Host,
            ReferenceExpression.Create($"nats --server nats://localhost:{container.GetEndpoint("tcp").Property(EndpointProperty.Port)}"));

        var connect = await ResolveAsync(container.Resource, CreateSnapshot(KnownResourceStates.Starting, containerId: null), runtime: null);

        Assert.Equal("nats --server nats://localhost:14222", connect?.Command);
    }

    [Fact]
    public async Task LowercasesTheRuntimeReportedByOrchestration()
    {
        // DCP reports the runtime as configured, so ASPIRE_CONTAINER_RUNTIME=WSLC is reported as "WSLC".
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("db", "image")
            .WithConnectCommandLine("client", ConnectCommandLineLocation.Container, ReferenceExpression.Create($"exec client"));

        var connect = await ResolveAsync(container.Resource, "3f9c2a6b1d4e", "WSLC");

        Assert.StartsWith("wslc exec -i 3f9c2a6b1d4e ", connect?.Command);
    }

    private static Task<ResourceSnapshotConnect?> ResolveAsync(IResource resource, string containerId, string? runtime)
        => ResolveAsync(resource, CreateSnapshot(KnownResourceStates.Running, containerId), runtime);

    private static Task<ResourceSnapshotConnect?> ResolveAsync(IResource resource, CustomResourceSnapshot snapshot, string? runtime)
        => ConnectCommandLineResolver.ResolveAsync(
            resource,
            snapshot,
            runtime,
            NullLogger.Instance,
            CancellationToken.None);

    private static CustomResourceSnapshot CreateSnapshot(string state, string? containerId) => new()
    {
        ResourceType = KnownResourceTypes.Container,
        State = new ResourceStateSnapshot(state, null),
        Properties = containerId is null
            ? []
            : ImmutableArray.Create(new ResourcePropertySnapshot(KnownProperties.Container.Id, containerId))
    };

    // Stands in for any subclass of the unsealed EndpointReferenceExpression, which the resolver must not trust.
    private sealed class DerivedEndpointReferenceExpression(EndpointReference endpointReference, EndpointProperty property)
        : EndpointReferenceExpression(endpointReference, property);
}
