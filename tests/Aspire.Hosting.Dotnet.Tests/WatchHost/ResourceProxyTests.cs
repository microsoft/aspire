// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias WatchHost;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.InternalTesting;
using WatchHost::Aspire.Hosting.Dotnet.WatchHost;
using WatchHostProtocol = WatchHost::Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol;

namespace Aspire.Hosting.Dotnet.Tests.WatchHost;

public class ResourceProxyTests(ITestOutputHelper outputHelper)
{
    private const string EntryPoint = "/src/Api/Api.csproj";

    [Fact]
    public void ParsesOptionsAndApplicationArguments()
    {
        string[] args =
        [
            "--server", "watch-resources", "--entrypoint", EntryPoint, "--launch-gate", "/run/launched-api",
            "--working-directory", "/data/run dir", "--", "--urls", "http://localhost:5000", "--server", "--"
        ];

        Assert.True(ResourceProxy.TryParse(args, out var options, out var error));

        Assert.Null(error);
        Assert.Equal("watch-resources", options.Server);
        Assert.Equal(EntryPoint, options.EntryPoint);
        Assert.Equal("/run/launched-api", options.LaunchGate);
        Assert.Equal("/data/run dir", options.WorkingDirectory);
        Assert.Equal(["--urls", "http://localhost:5000", "--server", "--"], options.ApplicationArguments);
    }

    [Fact]
    public void LaunchGateWorkingDirectoryAndApplicationArgumentsAreOptional()
    {
        Assert.True(ResourceProxy.TryParse(["--entrypoint", EntryPoint, "--server", "watch-resources"], out var options, out _));

        Assert.Equal("watch-resources", options.Server);
        Assert.Equal(EntryPoint, options.EntryPoint);
        Assert.Null(options.LaunchGate);
        Assert.Null(options.WorkingDirectory);
        Assert.Empty(options.ApplicationArguments);
    }

    [Theory]
    [InlineData(new[] { "--server", "s" }, "--server and --entrypoint are required.")]
    [InlineData(new[] { "--entrypoint", "e", "--", "--server", "s" }, "--server and --entrypoint are required.")]
    [InlineData(new[] { "--server", "s", "--entrypoint", "e", "--verbose" }, "unexpected argument '--verbose'.")]
    [InlineData(new[] { "--server", "s", "--entrypoint" }, "--entrypoint requires a value.")]
    [InlineData(new[] { "--server", "", "--entrypoint", "e" }, "--server requires a value.")]
    [InlineData(new[] { "--server", "s", "--entrypoint", "e", "--server", "t" }, "--server is specified more than once.")]
    public void RejectsInvalidArguments(string[] args, string expectedError)
    {
        Assert.False(ResourceProxy.TryParse(args, out _, out var error));

        Assert.Equal(expectedError, error);
    }

    [Fact]
    public async Task InvalidArgumentsExitWithUsage()
    {
        var output = new MemoryStream();
        var error = new MemoryStream();

        var exitCode = await ResourceProxy.RunAsync(["--server", "s"], _ => null, output, error, CancellationToken.None);

        Assert.Equal(64, exitCode);
        Assert.Equal(0, output.Length);
        Assert.Equal($"dotnet-watch proxy: --server and --entrypoint are required.{Environment.NewLine}", Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public void ForwardsOnlyListedVariablesThatTheProxyHas()
    {
        var proxyEnvironment = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://localhost:5380",
            ["ConnectionStrings__db"] = "Host=db;Password=secret",
            ["EMPTY_SETTING"] = "",
            ["ASPIRE_DOTNET_WATCH_CLEANUP_MARKER"] = "/run/cleanup",
            ["aspire_dotnet_watch_restore_env"] = "TMPDIR",
            ["Kestrel__Certificates__Default__Password"] = "inherited-password",
            ["PATH"] = "/usr/bin",
        };

        var forwarded = ResourceLaunchRequest.CollectForwardedEnvironment(
            ["ASPNETCORE_URLS", "ConnectionStrings__db", "EMPTY_SETTING", "MISSING_SETTING", "ASPIRE_DOTNET_WATCH_CLEANUP_MARKER", "aspire_dotnet_watch_restore_env"],
            proxyEnvironment.GetValueOrDefault);

        Assert.Equal(new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://localhost:5380",
            ["ConnectionStrings__db"] = "Host=db;Password=secret",
            ["EMPTY_SETTING"] = "",
        }, forwarded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResetsWatcherOnlyVariablesThatTheServiceDoesNotSet(bool ignoreCase)
    {
        var proxyEnvironment = new Dictionary<string, string> { ["TMPDIR"] = "/tmp/user", ["Configuration"] = "Release" };
        var environment = new Dictionary<string, string> { ["Configuration"] = "Debug" };

        ResourceLaunchRequest.AddRestoredEnvironment(
            environment,
            ["TMPDIR", "CONFIGURATION", "Configuration", "MSBuildSDKsPath", "ASPIRE_DOTNET_WATCH_SERVER_SHUTDOWN_GRACE_MS"],
            proxyEnvironment.GetValueOrDefault,
            ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // On Windows, where names ignore case, CONFIGURATION is the service's own Configuration. Elsewhere it is a
        // separate variable that the proxy does not have, so the request resets it with an empty value.
        var expected = new Dictionary<string, string> { ["Configuration"] = "Debug", ["TMPDIR"] = "/tmp/user", ["MSBuildSDKsPath"] = "" };
        if (!ignoreCase)
        {
            expected["CONFIGURATION"] = "";
        }

        Assert.Equal(expected, environment);
    }

    [Fact]
    public void NameListsKeepEveryName()
    {
        // A variable name can contain every character but '=', ';' included.
        string[] names = ["ASPNETCORE_URLS", "FOO;BAR", "quote\"back\\slash", "héllo wörld"];

        Assert.True(WatchHostProtocol.TryParseVariableNames(WatchHostProtocol.FormatVariableNames([.. names, ""]), out var parsed));
        Assert.Equal(names, parsed);
        Assert.Equal("""["ASPNETCORE_URLS","ConnectionStrings__db"]""", WatchHostProtocol.FormatVariableNames(["ASPNETCORE_URLS", "ConnectionStrings__db"]));

        // A missing or empty list names no variables.
        Assert.True(WatchHostProtocol.TryParseVariableNames(null, out var missing));
        Assert.Empty(missing);
        Assert.True(WatchHostProtocol.TryParseVariableNames("", out var empty));
        Assert.Empty(empty);
    }

    [Theory]
    [InlineData("ASPNETCORE_URLS;ConnectionStrings__db")]
    [InlineData("\"ASPNETCORE_URLS\"")]
    [InlineData("""{"ASPNETCORE_URLS":true}""")]
    [InlineData("""["ASPNETCORE_URLS",1]""")]
    [InlineData("""["ASPNETCORE_URLS",null]""")]
    [InlineData("[\"ASPNETCORE_URLS\"")]
    public void MalformedNameListsAreRejected(string value)
    {
        Assert.False(WatchHostProtocol.TryParseVariableNames(value, out var names));
        Assert.Null(names);
    }

    [Fact]
    public void ListedNamesAreForwardedWhole()
    {
        // FOO;BAR is one variable, so the unlisted FOO and BAR stay out of the request.
        var proxyEnvironment = new Dictionary<string, string>
        {
            ["ASPIRE_DOTNET_WATCH_FORWARD_ENV"] = """["FOO;BAR"]""",
            ["FOO;BAR"] = "listed",
            ["FOO"] = "unlisted",
            ["BAR"] = "unlisted",
        };

        var request = JsonNode.Parse(ResourceLaunchRequest.Create(EntryPoint, null, [], proxyEnvironment.GetValueOrDefault));

        Assert.True(JsonNode.DeepEquals(new JsonObject { ["FOO;BAR"] = "listed" }, request?["EnvironmentVariables"]));
    }

    [Theory]
    [InlineData("ASPIRE_DOTNET_WATCH_FORWARD_ENV")]
    [InlineData("ASPIRE_DOTNET_WATCH_RESTORE_ENV")]
    public async Task MalformedNameListExitsWithUsage(string variable)
    {
        var environment = new Dictionary<string, string> { [variable] = "APPLICATION_SETTING;OTHER_SETTING" };
        var output = new MemoryStream();
        var error = new MemoryStream();

        var exitCode = await ResourceProxy.RunAsync(["--server", "unused", "--entrypoint", EntryPoint], environment.GetValueOrDefault, output, error, CancellationToken.None);

        Assert.Equal(64, exitCode);
        Assert.Equal(0, output.Length);
        Assert.Equal($"dotnet-watch proxy: {variable} is not a JSON array of variable names.{Environment.NewLine}", Encoding.UTF8.GetString(error.ToArray()));
    }

    [Theory]
    [InlineData("/src/Api/Api.csproj", "--project")]
    [InlineData("/src/Api/Api.FSPROJ", "--project")]
    [InlineData("/src/Api/Api.vbproj", "--project")]
    [InlineData("/src/Scripts/ticker.cs", "--file")]
    public void RunOptionsNameTheEntryPoint(string entryPoint, string option)
    {
        Assert.Equal([option, entryPoint], ResourceLaunchRequest.GetRunOptions(entryPoint, workingDirectory: null, new Dictionary<string, string>()));
    }

    [Fact]
    public void RunOptionsPassTheWorkingDirectoryAndListedPublicTrustPaths()
    {
        var forwarded = new Dictionary<string, string>
        {
            ["SSL_CERT_FILE"] = "/certs/authority.pem",
            ["SSL_CERT_DIR"] = "",
            ["Kestrel__Certificates__Default__Password"] = "secret",
        };

        Assert.Equal(
            ["--project", EntryPoint, "-p:RunWorkingDirectory=/data/a%3Bb%2Cc%25d", "-e", "SSL_CERT_DIR=", "-e", "SSL_CERT_FILE=/certs/authority.pem"],
            ResourceLaunchRequest.GetRunOptions(EntryPoint, "/data/a;b,c%d", forwarded));
    }

    [Fact]
    public async Task LaunchRequestsKeepSecretsOnThePipe()
    {
        (string EntryPoint, string? WorkingDirectory, string[] ApplicationArguments, Dictionary<string, string> Environment)[] services =
        [
            (EntryPoint, "/data/run dir", ["--framework", "literal-framework", "two words"], new()
            {
                ["ASPIRE_DOTNET_WATCH_FORWARD_ENV"] = """["SSL_CERT_DIR","SSL_CERT_FILE","Kestrel__Certificates__Default__Password","APPLICATION_SETTING"]""",
                ["ASPIRE_DOTNET_WATCH_RESTORE_ENV"] = """["TMPDIR","Configuration","APPLICATION_SETTING"]""",
                ["SSL_CERT_DIR"] = "/public certs/roots",
                ["SSL_CERT_FILE"] = "/public certs/authority.pem",
                ["Kestrel__Certificates__Default__Password"] = "test-password",
                ["APPLICATION_SETTING"] = "pipe-only",
                // Not under any operating system's temporary folder, which Verify would scrub (on Linux it is /tmp/).
                ["TMPDIR"] = "/scratch/service-temp",
            }),
            ("/src/Scripts/ticker.cs", null, [], new()
            {
                ["ASPIRE_DOTNET_WATCH_FORWARD_ENV"] = """["SSL_CERT_FILE"]""",
                ["SSL_CERT_FILE"] = "/other public certs/authority.pem",
                ["Kestrel__Certificates__Default__Password"] = "unlisted-password",
            }),
            ("/src/Ordinary/Ordinary.csproj", null, ["--verbose"], new()),
        ];

        var requests = new JsonArray();
        foreach (var service in services)
        {
            requests.Add(JsonNode.Parse(ResourceLaunchRequest.Create(
                service.EntryPoint, service.WorkingDirectory, service.ApplicationArguments, service.Environment.GetValueOrDefault)));
        }

        await Verify(requests.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), "json");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(70_000)]
    public async Task StringFramingRoundTrips(int length)
    {
        var value = new string('é', length);
        using var stream = new MemoryStream();

        await ResourceProxy.WriteStringAsync(stream, value, CancellationToken.None);
        stream.Position = 0;

        Assert.Equal(value, await ResourceProxy.ReadStringAsync(stream, CancellationToken.None));
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public async Task LengthPrefixesMatchBinaryWriter()
    {
        // The watcher reads lengths with the 7-bit encoding of BinaryWriter.Write7BitEncodedInt.
        foreach (var length in new[] { 0, 1, 127, 128, 16_383, 16_384, 70_000, 2_097_151, 2_097_152 })
        {
            var value = new string('a', length);
            using var expected = new MemoryStream();
            using (var writer = new BinaryWriter(expected, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write7BitEncodedInt(length);
                writer.Write(Encoding.UTF8.GetBytes(value));
            }

            using var actual = new MemoryStream();
            await ResourceProxy.WriteStringAsync(actual, value, CancellationToken.None);

            Assert.Equal(expected.ToArray(), actual.ToArray());
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x05, (byte)'a' })]
    [InlineData(new byte[] { 0x80 })]
    [InlineData(new byte[] { })]
    public async Task ReadingATruncatedRecordFails(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);

        await Assert.ThrowsAsync<EndOfStreamException>(() => ResourceProxy.ReadStringAsync(stream, CancellationToken.None));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x10 })]
    [InlineData(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x08 })]
    public async Task ReadingAnInvalidLengthFails(byte[] bytes)
    {
        // A fifth length byte that uses more than the remaining four bits, and a length of 2^31, which is not an Int32.
        using var stream = new MemoryStream(bytes);

        await Assert.ThrowsAsync<InvalidDataException>(() => ResourceProxy.ReadStringAsync(stream, CancellationToken.None));
    }

    [Fact]
    public async Task ForwardsOutputUntilTheServerDisconnects()
    {
        var server = new FakeResourceServer();
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_DOTNET_WATCH_FORWARD_ENV"] = """["APPLICATION_SETTING"]""",
            ["APPLICATION_SETTING"] = "pipe-only",
        };
        var output = new MemoryStream();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(
            ["--server", server.PipeName, "--entrypoint", EntryPoint, "--", "--urls", "http://localhost:5000"],
            environment.GetValueOrDefault, output, error, CancellationToken.None);
        await using (var connection = await server.AcceptAsync())
        {
            Assert.Equal(1, connection.Version);
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse(ResourceLaunchRequest.Create(EntryPoint, null, ["--urls", "http://localhost:5000"], environment.GetValueOrDefault)),
                JsonNode.Parse(connection.Request)));

            await connection.AcknowledgeAsync(1);
            await connection.WriteRecordAsync(1, "started");
            await connection.WriteRecordAsync(2, "warning: héllo ✓");
            await connection.WriteRecordAsync(1, "");
        }

        Assert.Equal(75, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal($"started{Environment.NewLine}{Environment.NewLine}", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(
            $"warning: héllo ✓{Environment.NewLine}dotnet-watch proxy: the watch server disconnected; the application's exit status is unknown.{Environment.NewLine}",
            Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task ForwardsLinesOfAnyLengthWhole()
    {
        // A line of 20 MiB, which the proxy relays in many pieces, followed by a short line that must still be in step.
        var longLine = new string('x', 20 * 1024 * 1024);
        var server = new FakeResourceServer();
        var output = new MemoryStream();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, output, error, CancellationToken.None);
        await using (var connection = await server.AcceptAsync())
        {
            await connection.AcknowledgeAsync(1);
            await connection.WriteRecordAsync(1, longLine);
            await connection.WriteRecordAsync(1, "next");
        }

        Assert.Equal(75, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal(
            $"dotnet-watch proxy: the watch server disconnected; the application's exit status is unknown.{Environment.NewLine}",
            Encoding.UTF8.GetString(error.ToArray()));
        // Compared as bytes, so that a failure does not print 20 MiB of text.
        var expected = Encoding.UTF8.GetBytes($"{longLine}{Environment.NewLine}next{Environment.NewLine}");
        Assert.Equal(expected.Length, output.Length);
        Assert.True(expected.AsSpan().SequenceEqual(output.ToArray()), "The relayed output differs from the lines that the watcher sent.");
    }

    [Fact]
    public async Task RejectedRequestExitsWithRejected()
    {
        var server = new FakeResourceServer();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, new MemoryStream(), error, CancellationToken.None);
        await using (var connection = await server.AcceptAsync())
        {
            await connection.AcknowledgeAsync(0);
        }

        Assert.Equal(70, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal($"dotnet-watch proxy: the watch server rejected the launch request for '{EntryPoint}'.{Environment.NewLine}", Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task AServerThatDisconnectsWithoutAnAnswerExitsWithDisconnected()
    {
        var server = new FakeResourceServer();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, new MemoryStream(), error, CancellationToken.None);
        await using (await server.AcceptAsync())
        {
        }

        Assert.Equal(75, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal($"dotnet-watch proxy: the watch server disconnected before it answered the launch request.{Environment.NewLine}", Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task OutputThatCannotBeWrittenIsNotBlamedOnTheServer()
    {
        var server = new FakeResourceServer();
        var output = new MemoryStream([], writable: false);
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, output, error, CancellationToken.None);
        await using var connection = await server.AcceptAsync();
        await connection.AcknowledgeAsync(1);
        await connection.WriteRecordAsync(1, "started");

        Assert.Equal(75, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal(
            $"dotnet-watch proxy: could not write the application's output: Stream does not support writing.{Environment.NewLine}",
            Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task UnexpectedRecordTypeEndsTheConnection()
    {
        var server = new FakeResourceServer();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, new MemoryStream(), error, CancellationToken.None);
        await using var connection = await server.AcceptAsync();
        await connection.AcknowledgeAsync(1);
        await connection.WriteRecordTypeAsync(3);

        Assert.Equal(75, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal(
            $"dotnet-watch proxy: the watch server connection failed: Unexpected output record type 0x03.{Environment.NewLine}",
            Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task ConnectTimesOutWithoutAServer()
    {
        var server = new FakeResourceServer();
        var environment = new Dictionary<string, string> { ["ASPIRE_DOTNET_WATCH_PROXY_CONNECT_TIMEOUT_SECONDS"] = "1" };
        var error = new MemoryStream();

        var exitCode = await ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], environment.GetValueOrDefault, new MemoryStream(), error, CancellationToken.None)
            .DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(69, exitCode);
        Assert.Equal($"dotnet-watch proxy: timed out after 1 s connecting to the watch server.{Environment.NewLine}", Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task StopWhileConnectingExitsWithZero()
    {
        var server = new FakeResourceServer();
        using var stop = new CancellationTokenSource();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, new MemoryStream(), error, stop.Token);
        stop.Cancel();

        Assert.Equal(0, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal(0, error.Length);
    }

    [Fact]
    public async Task StopWhileWaitingAtTheLaunchGateExitsWithZero()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");
        using var holder = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(holder);
        var server = new FakeResourceServer();
        using var stop = new CancellationTokenSource();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(
            ["--server", server.PipeName, "--entrypoint", EntryPoint, "--launch-gate", marker], _ => null, new MemoryStream(), error, stop.Token);
        stop.Cancel();

        Assert.Equal(0, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Equal(0, error.Length);
    }

    [Fact]
    public async Task StopAfterConnectingExitsWithZeroAndDisconnects()
    {
        var server = new FakeResourceServer();
        using var stop = new CancellationTokenSource();
        var output = new MemoryStream();
        var error = new MemoryStream();

        var proxy = ResourceProxy.RunAsync(["--server", server.PipeName, "--entrypoint", EntryPoint], _ => null, output, error, stop.Token);
        await using var connection = await server.AcceptAsync();
        await connection.AcknowledgeAsync(1);
        stop.Cancel();

        Assert.Equal(0, await proxy.DefaultTimeout(TestConstants.LongTimeoutDuration));
        await connection.WaitForProxyToDisconnectAsync();
        Assert.Equal(0, error.Length);
    }
}
