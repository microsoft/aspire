// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using Aspire.Cli.Documentation.Docs;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Documentation.Docs;

public class DocsCacheTests(ITestOutputHelper outputHelper)
{
    private const string DefaultLlmsTxtUrl = DocsSourceConfiguration.DefaultLlmsTxtUrl;

    [Fact]
    public async Task FetchDocsAsync_PersistsFriendlyLlmsCacheFileName()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var configuration = new ConfigurationBuilder().Build();
        var cache = CreateCache(workspace, memoryCache);

        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("# Content")
        };

        using var handler = new MockHttpMessageHandler(response);
        using var httpClient = new HttpClient(handler);
        var fetcher = new DocsFetcher(httpClient, cache, configuration, NullLogger<DocsFetcher>.Instance);

        _ = await fetcher.FetchDocsAsync().DefaultTimeout();

        var cacheFiles = Directory.GetFiles(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "cache", "docs"))
            .Select(Path.GetFileName)
            .ToArray();

        var expectedStem = DocsSourceConfiguration.GetContentCacheKey(DocsSourceConfiguration.DefaultLlmsTxtUrl);
        Assert.Equal([$"{expectedStem}.json"], cacheFiles);
    }

    [Fact]
    public async Task GetIndexAsync_ClearsLegacyUrlBackedDocsFiles_WhenModernIndexExists()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = CreateCache(workspace, memoryCache);
        var contentCache = CreateContentCache(workspace, memoryCache);

        WriteLegacyDocument(workspace, DefaultLlmsTxtUrl, "# Legacy Content", "\"legacy-etag\"");
        var legacyIndexKey = DocsSourceConfiguration.GetLegacyIndexCacheKey(DefaultLlmsTxtUrl);
        await contentCache.SetJsonAsync(
            legacyIndexKey,
            [
                new LlmsDocument
                {
                    Title = "Legacy Document",
                    Slug = "legacy-document",
                    Content = "# Legacy Document",
                    Sections = [],
                    Summary = "Legacy summary"
                }
            ],
            Aspire.Cli.JsonSourceGenerationContext.Default.LlmsDocumentArray).DefaultTimeout();
        await contentCache.SetAsync($"{legacyIndexKey}:fingerprint", "legacy-fingerprint").DefaultTimeout();
        await cache.SetIndexAsync(
            [
                new LlmsDocument
                {
                    Title = "Document",
                    Slug = "document",
                    Content = "# Document",
                    Sections = [],
                    Summary = "Summary"
                }
            ]).DefaultTimeout();
        await cache.SetIndexSourceFingerprintAsync("current-fingerprint").DefaultTimeout();

        _ = await cache.GetIndexAsync().DefaultTimeout();
        _ = await cache.GetIndexSourceFingerprintAsync().DefaultTimeout();

        var cacheFiles = Directory.GetFiles(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "cache", "docs"))
            .Select(Path.GetFileName)
            .ToArray();

        var legacyStem = SanitizeForFileName(DefaultLlmsTxtUrl);
        var friendlyStem = DocsSourceConfiguration.GetContentCacheKey(DefaultLlmsTxtUrl);
        Assert.DoesNotContain($"{legacyStem}.txt", cacheFiles);
        Assert.DoesNotContain($"{legacyStem}.etag.txt", cacheFiles);
        Assert.DoesNotContain($"index_{legacyStem}.json", cacheFiles);
        Assert.DoesNotContain($"index_{legacyStem}_fingerprint.txt", cacheFiles);
        Assert.Contains($"index_{friendlyStem}.json", cacheFiles);
        Assert.Contains($"index_{friendlyStem}_fingerprint.txt", cacheFiles);
    }

    [Fact]
    public async Task SetIndexAsync_RoundTripsSourceUrlThroughDisk()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using (var writeMemoryCache = new MemoryCache(new MemoryCacheOptions()))
        {
            await CreateCache(workspace, writeMemoryCache).SetIndexAsync(
            [
                new LlmsDocument { Title = "With Source", Slug = "with-source", Content = "# With Source", Sections = [], SourceUrl = "https://aspire.dev/with-source/" },
                new LlmsDocument { Title = "Without Source", Slug = "without-source", Content = "# Without Source", Sections = [] }
            ]).DefaultTimeout();
        }

        // A fresh memory cache forces the index to be read back from the JSON file.
        using var readMemoryCache = new MemoryCache(new MemoryCacheOptions());
        var documents = await CreateCache(workspace, readMemoryCache).GetIndexAsync().DefaultTimeout();

        Assert.NotNull(documents);
        Assert.Collection(documents,
            d => Assert.Equal("https://aspire.dev/with-source/", d.SourceUrl),
            d => Assert.Null(d.SourceUrl));
    }

    [Fact]
    public async Task SetAsync_ReplacesSeparateFilesOfEarlierVersions()
    {
        const string key = "llms";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        WriteLegacyDocument(workspace, key, "# Old", "\"old\"");

        await AssertCachedAsync(workspace, key, "# Old", "\"old\"");

        using (var memoryCache = new MemoryCache(new MemoryCacheOptions()))
        {
            await CreateCache(workspace, memoryCache).SetAsync(key, "# New", "\"new\"").DefaultTimeout();
        }

        await AssertCachedAsync(workspace, key, "# New", "\"new\"");
        Assert.Equal([$"{key}.json"], Directory.GetFiles(GetDocsCacheDirectory(workspace)).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetAsync_WriteFails_KeepsMatchingContentAndETag(bool legacy)
    {
        const string key = "llms";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = CreateCache(workspace, memoryCache);
        if (legacy)
        {
            WriteLegacyDocument(workspace, key, "# Old", "\"old\"");
        }
        else
        {
            await cache.SetAsync(key, "# Old", "\"old\"").DefaultTimeout();
        }

        // A directory in place of the temporary file makes the write fail.
        Directory.CreateDirectory(Path.Combine(GetDocsCacheDirectory(workspace), $"{key}.json.tmp"));
        await cache.SetAsync(key, "# New", "\"new\"").DefaultTimeout();

        await AssertCachedAsync(workspace, key, "# Old", "\"old\"");
    }

    private static async Task AssertCachedAsync(TemporaryWorkspace workspace, string key, string content, string etag)
    {
        // A fresh memory cache forces the entry to be read back from disk, like in the next CLI run.
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = CreateCache(workspace, memoryCache);

        Assert.Equal(content, await cache.GetAsync(key).DefaultTimeout());
        Assert.Equal(etag, await cache.GetETagAsync(key).DefaultTimeout());
    }

    // Earlier CLI versions stored the content in "{key}.txt" and the ETag in "{key}.etag.txt".
    private static void WriteLegacyDocument(TemporaryWorkspace workspace, string key, string content, string etag)
    {
        var directory = Directory.CreateDirectory(GetDocsCacheDirectory(workspace)).FullName;
        File.WriteAllText(Path.Combine(directory, $"{SanitizeForFileName(key)}.txt"), content);
        File.WriteAllText(Path.Combine(directory, $"{SanitizeForFileName(key)}.etag.txt"), etag);
    }

    private static string GetDocsCacheDirectory(TemporaryWorkspace workspace)
        => Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "cache", "docs");

    private static string SanitizeForFileName(string value)
    {
        var result = new char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            result[i] = char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_';
        }

        return new string(result);
    }

    private static DocsCache CreateCache(TemporaryWorkspace workspace, IMemoryCache memoryCache)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new DocsCache(memoryCache, CreateExecutionContext(workspace), configuration, NullLogger<DocsCache>.Instance);
    }

    private static Aspire.Cli.Documentation.FileBackedDocumentContentCache CreateContentCache(TemporaryWorkspace workspace, IMemoryCache memoryCache)
        => new(memoryCache, CreateExecutionContext(workspace), "docs", NullLogger<DocsCache>.Instance);

    private static CliExecutionContext CreateExecutionContext(TemporaryWorkspace workspace)
        => new(
            workspace.WorkspaceRoot,
            new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives")),
            new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "cache")),
            new DirectoryInfo(Path.Combine(Path.GetTempPath(), "aspire-test-runtimes")),
            new DirectoryInfo(Path.Combine(Path.GetTempPath(), "aspire-test-logs")),
            "test.log",
            identityChannel: "local");
}
