// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "5")]
public class AspireStoreTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void Create_ShouldInitializeStore()
    {
        var store = CreateStore();

        Assert.NotNull(store);
        Assert.True(Directory.Exists(Path.GetDirectoryName(store.BasePath)));
    }

    [Fact]
    public void BasePath_ShouldBeAbsolute()
    {
        var store = CreateStore();

        var path = store.BasePath;

        Assert.True(Path.IsPathRooted(path));
    }

    [Fact]
    public void BasePath_ShouldUseConfiguration()
    {
        var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration[AspireStore.AspireStorePathKeyName] = Path.GetTempPath();
        var app = builder.Build();
        var store = app.Services.GetRequiredService<IAspireStore>();

        var path = store.BasePath;

        Assert.DoesNotContain($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", path);
        Assert.Contains(Path.GetTempPath(), path);
    }

    [Fact]
    public void BasePath_ShouldBePrefixed_WhenUsingConfiguration()
    {
        var store = CreateStore();

        var path = store.BasePath;

        Assert.Contains(".aspire", path);
    }

    [Fact]
    public void BasePath_ShouldFallbackToAppHostAspireDirectory_WhenIntermediateOutputMetadataIsUnavailable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            AssemblyName = typeof(string).Assembly.GetName().Name,
            ProjectDirectory = workspace.WorkspaceRoot.FullName
        });

        using var app = builder.Build();
        var store = app.Services.GetRequiredService<IAspireStore>();

        Assert.Equal(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire"), store.BasePath);
    }

    [Fact]
    public void GetOrCreateFileWithContent_ShouldCreateFile_WithStreamContent()
    {
        var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration[AspireStore.AspireStorePathKeyName] = Path.GetTempPath();
        var app = builder.Build();
        var store = app.Services.GetRequiredService<IAspireStore>();

        var filename = "testfile2.txt";
        var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("Test content"));
        var filePath = store.GetFileNameWithContent(filename, content);

        Assert.True(File.Exists(filePath));
        Assert.Equal("Test content", File.ReadAllText(filePath));
    }

    [Fact]
    public void GetOrCreateFileWithContent_ShouldCreateFile_WithFileContent()
    {
        var store = CreateStore();

        var filename = "testfile2.txt";
        var tempFilename = Path.GetTempFileName();
        File.WriteAllText(tempFilename, "Test content");
        var filePath = store.GetFileNameWithContent(filename, tempFilename);

        Assert.True(File.Exists(filePath));
        Assert.Equal("Test content", File.ReadAllText(filePath));

        try
        {
            File.Delete(tempFilename);
        }
        catch
        {
        }
    }

    [Fact]
    public void GetOrCreateFileWithContent_Throws_WhenSourceDoesntExist()
    {
        var store = CreateStore();

        Assert.Throws<FileNotFoundException>(() => store.GetFileNameWithContent("testfile.txt", "randomfilename.txt"));
    }

    [Fact]
    public void GetOrCreateFileWithContent_ShouldNotRecreateFile()
    {
        var store = CreateStore();

        var filename = "testfile3.txt";
        var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("Test content"));
        var filePath = store.GetFileNameWithContent(filename, content);

        File.WriteAllText(filePath, "updated");

        content.Position = 0;
        var filePath2 = store.GetFileNameWithContent(filename, content);
        var content2 = File.ReadAllText(filePath2);

        Assert.Equal("updated", content2);
    }

    [Fact]
    public async Task GetFileNameWithContent_ReturnsCompleteFile_WhenStoresCreateTheSameFileConcurrently()
    {
        const int StoreCount = 4;
        const int Iterations = 50;

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var directoryService = new FileSystemService(new ConfigurationBuilder().Build(), new Aspire.Shared.TemporaryStorage());
        using var barrier = new Barrier(StoreCount);

        // Separate store instances over one directory stand in for AppHosts that share an obj folder.
        // Dedicated threads keep the barrier from depending on thread pool growth.
        var tasks = Enumerable.Range(0, StoreCount).Select(_ => Task.Factory.StartNew(() =>
        {
            var failures = new List<string>();

            try
            {
                var store = new AspireStore(workspace.Path, directoryService);

                for (var i = 0; i < Iterations; i++)
                {
                    // Different content each time gives every iteration a new final path to race for.
                    var expected = new string((char)('a' + i % 26), 64 * 1024) + i;
                    using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(expected));
                    barrier.SignalAndWait();

                    try
                    {
                        if (File.ReadAllText(store.GetFileNameWithContent("settings.txt", content)) != expected)
                        {
                            failures.Add($"Iteration {i}: incomplete content.");
                        }
                    }
                    catch (IOException ex)
                    {
                        // Collect instead of throwing so that the other threads aren't left waiting at the barrier.
                        failures.Add($"Iteration {i}: {ex.Message}");
                    }
                }
            }
            catch
            {
                // Let the other threads go on without this one, so the test fails with this exception instead of
                // hanging at the barrier.
                barrier.RemoveParticipant();
                throw;
            }

            return failures;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Empty(results.SelectMany(failures => failures));

        // One file per distinct content also shows that no partial files are left behind.
        Assert.Equal(Iterations, Directory.GetFiles(workspace.Path).Length);
    }

    [Fact]
    public void GetFileNameWithContent_CreatesFile_WhenFinalNameIsNearFileSystemLimit()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var directoryService = new FileSystemService(new ConfigurationBuilder().Build(), new Aspire.Shared.TemporaryStorage());
        var store = new AspireStore(workspace.Path, directoryService);

        // The final name is "<name>.<12 hex chars>.txt", so this name makes a 240 character file name. Common file
        // systems allow 255, so a staging name that appended a GUID to the final name would go over the limit.
        var name = new string('a', 240 - ".000000000000.txt".Length);
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));

        var path = store.GetFileNameWithContent($"{name}.txt", content);

        Assert.Equal(240, Path.GetFileName(path).Length);
        Assert.Equal("content", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(workspace.Path));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "Windows supports long paths, so there's no whole-path limit to reach.")]
    public void GetFileNameWithContent_CreatesFile_WhenFinalPathIsAtPathLimit()
    {
        // PATH_MAX includes the terminating null: 4096 on Linux and 1024 on macOS. Stay 16 characters under it because
        // the kernel counts symlink expansion, such as /var to /private/var for the macOS temp directory.
        var finalPathLength = (OperatingSystem.IsMacOS() ? 1023 : 4095) - 16;
        const int HashedSuffixLength = 13; // "." and a 12 character hash.

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var directoryService = new FileSystemService(new ConfigurationBuilder().Build(), new Aspire.Shared.TemporaryStorage());

        // Nest directories until a template name of at most 4 characters gives the final path that length. A short
        // final name is the case where a staging name can be longer than the final name, and 16 characters of headroom
        // is less than the 19 or more that a 36 character staging name would add.
        var basePath = workspace.Path;
        var nameLength = finalPathLength - basePath.Length - 1 - HashedSuffixLength;
        while (nameLength > 4)
        {
            var segmentLength = Math.Min(200, nameLength - 2);
            basePath = Path.Combine(basePath, new string('d', segmentLength));
            nameLength -= segmentLength + 1;
        }

        var store = new AspireStore(basePath, directoryService);
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));

        var path = store.GetFileNameWithContent(new string('a', nameLength), content);

        Assert.Equal(finalPathLength, path.Length);
        Assert.Equal("content", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(basePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("./folder")]
    [InlineData(".\\folder")]
    [InlineData("folder")]
    [InlineData("obj/")]
    [InlineData("obj\\")]
    public void AspireStoreConstructor_ShouldThrow_IfNotAbsolutePath(string? basePath)
    {
        var directoryService = new FileSystemService(new ConfigurationBuilder().Build(), new Aspire.Shared.TemporaryStorage());
        Assert.ThrowsAny<Exception>(() => new AspireStore(basePath!, directoryService));
    }

    private static IAspireStore CreateStore()
    {
        var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration[AspireStore.AspireStorePathKeyName] = Path.GetTempPath();
        var app = builder.Build();
        return app.Services.GetRequiredService<IAspireStore>();
    }
}
