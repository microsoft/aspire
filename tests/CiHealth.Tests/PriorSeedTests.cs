// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using Xunit;

namespace CiHealth.Tests;

public class PriorSeedTests
{
    [Fact]
    public async Task AReadFailureRetriesOnceAndNeverBecomesABootstrap()
    {
        var attempts = 0;
        var head = new string('a', 40);
        var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<HttpRequestException>(() => PriorSeed.ReadAsync(head, _ =>
        {
            attempts++;
            throw new HttpRequestException("Connection lost");
        }, "microsoft/aspire", now, token));
        Assert.Equal(2, attempts);
        Assert.Null(await PriorSeed.ReadAsync("", _ => throw new InvalidOperationException("Unexpected download"), "microsoft/aspire", now, token));
    }

    [Fact]
    public async Task TruncationRetriesButInvalidContentDoesNot()
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json")));
        }
        var bytes = compressed.ToArray();
        var attempts = 0;
        var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var head = new string('a', 40);
        var token = TestContext.Current.CancellationToken;
        var snapshot = await PriorSeed.ReadAsync(head, _ => Task.FromResult(++attempts == 1 ? bytes[..^1] : bytes), "microsoft/aspire", now, token);
        Assert.Equal(2, attempts);
        Assert.NotNull(snapshot);

        attempts = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => PriorSeed.ReadAsync(head, _ =>
        {
            attempts++;
            return Task.FromResult<byte[]>([0, 1, 2]);
        }, "microsoft/aspire", now, token));
        Assert.Equal(1, attempts);
    }
}
