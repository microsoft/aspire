// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class StageUnpublishedNuGetPackagesTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;
    private readonly string _packagesPath;
    private readonly string _submissionPath;

    public StageUnpublishedNuGetPackagesTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _packagesPath = _workspace.CreateDirectory("packages").FullName;
        _submissionPath = Path.Combine(_workspace.Path, "submission");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task StagesOnlyMissingVersionsUsingNuspecIdentityAndPreservesOriginalBytes()
    {
        CreatePackage("published.nupkg", "Test.Existing", "1.2.3-BETA+ci");
        var newVersion = CreatePackage("new-version.nupkg", "Test.Existing", "2.0.0");
        var newId = CreatePackage("new-id.nupkg", "Test.New", "3.1.0");
        File.WriteAllText(Path.Combine(_packagesPath, "sidecar.json"), "{}");
        await using var registry = new FlatContainerStub(new Dictionary<string, (int, string)>
        {
            ["/v3-flatcontainer/test.existing/index.json"] = (200, """{"versions":["1.2.3-beta"]}"""),
            ["/v3-flatcontainer/test.new/index.json"] = (404, "")
        });

        var result = await RunStaging(registry.BaseUrl);

        result.EnsureSuccessful();
        Assert.Equal(
            ["/v3-flatcontainer/test.existing/index.json", "/v3-flatcontainer/test.new/index.json"],
            registry.Requests.Order(StringComparer.Ordinal));
        Assert.Equal(["new-id.nupkg", "new-version.nupkg"],
            Directory.EnumerateFiles(_submissionPath).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var original in new[] { newVersion, newId })
        {
            Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(Path.Combine(_submissionPath, Path.GetFileName(original))));
        }
        Assert.Contains("test.existing | 1.2.3-beta | Already published; skipping", result.Output);
        Assert.Contains("test.existing | 2.0.0 | Will publish (version not found)", result.Output);
        Assert.Contains("test.new | 3.1.0 | Will publish (ID not found)", result.Output);
        Assert.Contains("variable=HasPendingPackages;isOutput=true]True", result.Output);
    }

    [Theory]
    [InlineData("01.002.003.0+ci", "1.2.3")]
    [InlineData("01.002.003.04", "1.2.3.4")]
    [RequiresTools(["pwsh"])]
    public async Task ReportsNoPendingPackagesWhenEveryVersionIsPublished(string nuspecVersion, string registryVersion)
    {
        CreatePackage("test.nupkg", "Test.Existing", nuspecVersion);
        await using var registry = new FlatContainerStub(new Dictionary<string, (int, string)>
        {
            ["/v3-flatcontainer/test.existing/index.json"] = (200, $$"""{"versions":["{{registryVersion}}"]}""")
        });

        var result = await RunStaging(registry.BaseUrl);

        result.EnsureSuccessful();
        Assert.Empty(Directory.EnumerateFileSystemEntries(_submissionPath));
        Assert.Contains("All package versions are already on NuGet.org; skipping NuGet publishing.", result.Output);
        Assert.Contains("variable=HasPendingPackages;isOutput=true]False", result.Output);
    }

    [Theory]
    [InlineData(429, "", "HTTP 429")]
    [InlineData(503, "", "HTTP 503")]
    [InlineData(200, """{"versions":"1.0.0"}""", "valid versions array")]
    [InlineData(0, "", "lookup at")]
    [RequiresTools(["pwsh"])]
    public async Task UnknownRegistryResultFailsWithoutStagingAnyPackages(int status, string body, string diagnostic)
    {
        CreatePackage("new.nupkg", "Test.New", "1.0.0");
        CreatePackage("unknown.nupkg", "Test.Unknown", "2.0.0");
        await using var registry = new FlatContainerStub(new Dictionary<string, (int, string)>
        {
            ["/v3-flatcontainer/test.new/index.json"] = (404, ""),
            ["/v3-flatcontainer/test.unknown/index.json"] = (status, body)
        });

        var result = await RunStaging(registry.BaseUrl);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(Directory.Exists(_submissionPath));
        Assert.Contains(diagnostic, result.Output);
        Assert.DoesNotContain("variable=HasPendingPackages", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task RejectsInvalidPackageIdentityBeforeAnyRegistryLookup()
    {
        CreatePackage("valid.nupkg", "Test.New", "1.0.0");
        CreatePackage("invalid.nupkg", "Test.Invalid", "not-a-version");
        await using var registry = new FlatContainerStub(new Dictionary<string, (int, string)>());

        var result = await RunStaging(registry.BaseUrl);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing or invalid package version", result.Output);
        Assert.Empty(registry.Requests);
        Assert.False(Directory.Exists(_submissionPath));
    }

    private string CreatePackage(string name, string id, string version)
    {
        var path = Path.Combine(_packagesPath, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry($"{id}.nuspec").Open());
        writer.Write($"""
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata><id>{id}</id><version>{version}</version></metadata>
            </package>
            """);
        return path;
    }

    private async Task<CommandResult> RunStaging(string baseUrl)
    {
        using var cmd = new PowerShellCommand(Path.Combine(RepoRoot.Path, "eng", "scripts", "stage-unpublished-nuget-packages.ps1"), _output)
            .WithWorkingDirectory(RepoRoot.Path)
            .WithTimeout(TimeSpan.FromMinutes(1));
        return await cmd.ExecuteAsync("-PackagesPath", $"\"{_packagesPath}\"", "-SubmissionPath", $"\"{_submissionPath}\"", "-FlatContainer", baseUrl);
    }

    private sealed class FlatContainerStub : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;

        public FlatContainerStub(IReadOnlyDictionary<string, (int Status, string Body)> responses)
        {
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v3-flatcontainer/";
            _serve = Serve(responses, _stop.Token);
        }

        public string BaseUrl { get; }
        public ConcurrentQueue<string> Requests { get; } = new();

        private async Task Serve(IReadOnlyDictionary<string, (int Status, string Body)> responses, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                if (await reader.ReadLineAsync(token) is not { } request)
                {
                    continue;
                }
                while (await reader.ReadLineAsync(token) is { Length: > 0 })
                {
                }
                var path = request.Split(' ')[1];
                Requests.Enqueue(path);
                var (status, body) = responses.TryGetValue(path, out var response) ? response : (500, "");
                if (status != 0)
                {
                    var message = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} {((HttpStatusCode)status)}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(message, token);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _serve;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}
