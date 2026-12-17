// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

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
        using var compressed = SeedCodecTests.Compress(File.ReadAllBytes(SeedCodecTests.Fixture("github-seed-v3.json")));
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

    [Theory]
    [InlineData("microsoft/aspire", true, true)]
    [InlineData("microsoft/aspire", false, false)]
    [InlineData("example/aspire", true, false)]
    public async Task OnlyAnIntactOldSeedForThisRepositorySuggestsManualRebuild(string repository, bool intact, bool rebuild)
    {
        var fixture = File.ReadAllText(SeedCodecTests.Fixture("python-seed.json"));
        if (!intact)
        {
            fixture = fixture.Replace("9007199254740993", "9007199254740994", StringComparison.Ordinal);
        }
        using var compressed = SeedCodecTests.Compress(System.Text.Encoding.UTF8.GetBytes(fixture));
        var attempts = 0;
        var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PriorSeed.ReadAsync(new string('a', 40), _ =>
        {
            attempts++;
            return Task.FromResult(compressed.ToArray());
        }, repository, now, token));
        Assert.Equal(1, attempts);
        if (rebuild)
        {
            Assert.Contains("default-branch CI health workflow with rebuild enabled", error.Message);
            Assert.Contains("Archive the current seed ref and gzip", error.Message);
        }
        else
        {
            Assert.Equal(intact ? "Unsupported seed schema." : "Seed checksum mismatch.", error.Message);
        }
    }
}
