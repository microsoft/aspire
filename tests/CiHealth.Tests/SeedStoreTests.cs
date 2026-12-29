// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using Xunit;

namespace CiHealth.Tests;

public class SeedStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AzureInitializationRejectsMultipleResolvedDestinations(bool multiplePushUrls)
    {
        const string destination = "https://example.invalid/expected";
        const string secondDestination = "https://example.invalid/unexpected";
        using var store = new AzureSeedStore(destination, (_, args, _) =>
        {
            if (args.Contains("init") || args.Contains("add"))
            {
                return Task.FromResult(new ProcessResult(0, "", ""));
            }

            Assert.Contains("get-url", args);
            var output = args.Contains("--all") && args.Contains("--push") == multiplePushUrls
                ? $"{destination}\n{secondDestination}\n"
                : $"{destination}\n";
            return Task.FromResult(new ProcessResult(0, output, ""));
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AzureInitializationRejectsTwoPushUrlsReportedByGit()
    {
        var scratch = Directory.CreateTempSubdirectory("azure-seed-destinations-");
        var destination = Path.Combine(scratch.FullName, "expected.git");
        var secondDestination = Path.Combine(scratch.FullName, "unexpected.git");
        var token = TestContext.Current.CancellationToken;
        try
        {
            using var store = new AzureSeedStore(destination, async (directory, args, cancellation) =>
            {
                var result = await SeedStore.RunGitAsync(directory, args, cancellation);
                if (args is [.., "remote", "add", var name, _])
                {
                    Assert.Equal(0, result.ExitCode);
                    foreach (var url in new[] { destination, secondDestination })
                    {
                        var configured = await SeedStore.RunGitAsync(directory,
                            ["remote", "set-url", "--add", "--push", name, url], cancellation);
                        Assert.Equal(0, configured.ExitCode);
                    }
                }
                return result;
            });

            // Initialization only inspects local configuration; neither path needs a repository.
            await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(token));
        }
        finally
        {
            SeedStore.DeleteScratch(scratch);
        }
    }

    [Fact]
    public async Task AzurePublishesOnTopOfHistoryAndCannotOverwriteARacingWriter()
    {
        const string repositoryId = "synthetic-azure-repository";
        var scratch = Directory.CreateTempSubdirectory("azure-seed-test-");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var remote = Path.Combine(scratch.FullName, "destination.git");
            async Task<string> Git(params string[] args)
            {
                var result = await SeedStore.RunGitAsync(scratch.FullName, args, token);
                Assert.Equal(0, result.ExitCode);
                return result.Output.Trim();
            }

            await Git("init", "--bare", remote);
            var cutoff = new DateTimeOffset(2026, 12, 29, 1, 2, 3, TimeSpan.Zero);
            var now = cutoff.AddMinutes(1);
            var file = Path.Combine(scratch.FullName, AzureSeedStore.FileName);
            var racingFile = Path.Combine(scratch.FullName, "racing.json.gz");
            static void Write(string path, DateTimeOffset stamp)
            {
                using var stream = File.Create(path);
                SeedCodec.WriteGzip(stream, AzureSnapshot.Create(stamp, new(repositoryId, null), [], new(), new()));
            }

            using var initial = new AzureSeedStore(remote);
            await initial.InitializeAsync(token);
            Write(file, cutoff);
            var bootstrap = await initial.PublishAsync(file, "", repositoryId, now, token);
            var note = Path.Combine(scratch.FullName, "unrelated.txt");
            await File.WriteAllTextAsync(note, "another writer's file", token);
            await Git("--git-dir", remote, "read-tree", bootstrap);
            var noteBlob = await Git("--git-dir", remote, "hash-object", "-w", "--", note);
            await Git("--git-dir", remote, "update-index", "--add", "--cacheinfo", $"100644,{noteBlob},unrelated.txt");
            var tree = await Git("--git-dir", remote, "write-tree");
            var first = await Git("--git-dir", remote, "-c", "user.name=Test", "-c", "user.email=test@localhost",
                "commit-tree", tree, "-p", bootstrap, "-m", "Add an unrelated file");
            await Git("--git-dir", remote, "update-ref", SeedStore.Ref, first, bootstrap);
            using var racingWriter = new AzureSeedStore(remote);
            await racingWriter.InitializeAsync(token);
            string? second = null;
            using var staleWriter = new AzureSeedStore(remote)
            {
                BeforePush = async () => second = await racingWriter.PublishAsync(racingFile, first, repositoryId, now, token),
            };
            await staleWriter.InitializeAsync(token);
            Write(file, cutoff.AddSeconds(1));
            Write(racingFile, cutoff.AddSeconds(2));
            var stale = await Assert.ThrowsAsync<SeedGitException>(() => staleWriter.PublishAsync(file, first, repositoryId, now, token));
            Assert.Contains("captured lease", stale.Message);
            Assert.NotNull(second);
            Assert.Equal(second, await initial.LookupAsync(token));
            Assert.Equal(first, await Git("--git-dir", remote, "rev-parse", $"{second}^"));
            Assert.Equal("another writer's file", await Git("--git-dir", remote, "show", $"{SeedStore.Ref}:unrelated.txt"));
            var prior = await initial.ReadAsync(second, now, token);
            Assert.Equal(cutoff.AddSeconds(2), SeedValidation.Timestamp(prior!, "collected_at"));
        }
        finally
        {
            SeedStore.DeleteScratch(scratch);
        }
    }

    [Fact]
    public async Task ReadsPinnedSeedFromTheForkFetchRemoteNotItsPushRemote()
    {
        var scratch = Directory.CreateTempSubdirectory("ci-health-test-");
        var cancellation = TestContext.Current.CancellationToken;
        try
        {
            async Task Configure(params string[] args) =>
                Assert.Equal(0, (await SeedStore.RunGitAsync(scratch.FullName, args, cancellation)).ExitCode);
            await Configure("init");
            await Configure("remote", "add", "origin", "git@github.com:example/aspire.git");
            await Configure("remote", "set-url", "--push", "origin", "https://github.com/microsoft/aspire.git");

            var store = new SeedStore("origin", githubCredentials: false);
            Assert.Equal("example/aspire", await store.ResolveSeedRepositoryAsync(scratch.FullName, cancellation));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CancelStopsARunningGitHelper()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var scratch = Directory.CreateTempSubdirectory("ci-health-test-");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            var execution = ProcessRunner.RunAsync("/bin/sh",
                ["-c", "printf '%s' \"$$\" > pending; mv pending ready; exec sleep 120"],
                scratch.FullName, cancellationToken: cancellation.Token);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ready = Path.Combine(scratch.FullName, "ready");
            while (!File.Exists(ready))
            {
                if (execution.IsCompleted)
                {
                    throw new InvalidOperationException($"Process exited before its readiness receipt: {await execution}");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), startup.Token);
            }
            var pid = int.Parse(await File.ReadAllTextAsync(ready, cancellation.Token), CultureInfo.InvariantCulture);
            using var child = Process.GetProcessById(pid);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.True(child.HasExited);
        }
        finally
        {
            await cancellation.CancelAsync();
            scratch.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PublishesOneParentlessBlobAndRejectsAnOldOrAbsentLease()
    {
        var scratch = Directory.CreateTempSubdirectory("ci-health-test-");
        try
        {
            var remote = Path.Combine(scratch.FullName, "destination.git");
            var cancellation = TestContext.Current.CancellationToken;
            async Task<string> Inspect(params string[] args) =>
                (await SeedStore.RunGitAsync(scratch.FullName, args, cancellation)).Output.Trim();
            await Inspect("init", "--bare", remote);
            var store = new SeedStore(remote, githubCredentials: false);
            Assert.Equal("", await store.LookupAsync(cancellation));
            var seed = Path.Combine(scratch.FullName, SeedStore.FileName);
            var fixture = SeedCodecTests.Fixture("github-seed-v3.json");
            using (var file = File.Create(seed))
            using (var gzip = new GZipStream(file, CompressionMode.Compress))
            {
                gzip.Write(File.ReadAllBytes(fixture));
            }
            var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
            var config = SeedConfig.Read(SeedCodecTests.Fixture("producer-config.json"));
            var first = await store.PublishAsync(seed, "", "microsoft/aspire", now, cancellation,
                snapshot => Program.RequireConfiguredLanes(config, snapshot));
            Assert.Equal(first, await store.LookupAsync(cancellation));
            Assert.Equal(first, await Inspect("--git-dir", remote, "rev-list", "--parents", SeedStore.Ref));
            Assert.Equal(SeedStore.FileName, await Inspect("--git-dir", remote, "ls-tree", "--name-only", SeedStore.Ref));

            // Different snapshot bytes guarantee the second write is not a no-op.
            JsonObject envelope;
            using (var file = File.OpenRead(seed))
            {
                envelope = SeedCodec.Read(file, "microsoft/aspire", now);
            }
            envelope["collected_at"] = "2026-12-14T16:00:00Z";
            using (var file = File.Create(seed))
            {
                SeedCodec.Write(file, "microsoft/aspire", now, envelope);
            }
            await Assert.ThrowsAsync<SeedGitException>(() => store.PublishAsync(seed, "", "microsoft/aspire", now, cancellation));
            var second = await store.PublishAsync(seed, first, "microsoft/aspire", now, cancellation);
            Assert.NotEqual(first, second);

            envelope["collected_at"] = "2026-12-14T17:00:00Z";
            using (var file = File.Create(seed))
            {
                SeedCodec.Write(file, "microsoft/aspire", now, envelope);
            }
            await Assert.ThrowsAsync<SeedGitException>(() => store.PublishAsync(seed, first, "microsoft/aspire", now, cancellation));
            Assert.Equal(second, await store.LookupAsync(cancellation));

            var disconnected = new SeedStore(Path.Combine(scratch.FullName, "unavailable.git"), githubCredentials: false);
            var error = await Assert.ThrowsAsync<SeedGitException>(() =>
                disconnected.PublishAsync(seed, "", "microsoft/aspire", now, cancellation));
            Assert.Matches("Push outcome unknown for CI seed commit [a-f0-9]{40} on refs/heads/memory/ci-health", error.Message);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Fact]
    public void CleanupRemovesReadOnlyGitObjects()
    {
        var scratch = Directory.CreateTempSubdirectory("seed-cleanup-");
        try
        {
            var objects = Directory.CreateDirectory(Path.Combine(scratch.FullName, ".git", "objects", "ab"));
            var file = Path.Combine(objects.FullName, "object");
            File.WriteAllText(file, "object");
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

            SeedStore.DeleteScratch(scratch);

            Assert.False(Directory.Exists(scratch.FullName));
        }
        finally
        {
            if (Directory.Exists(scratch.FullName))
            {
                var file = Path.Combine(scratch.FullName, ".git", "objects", "ab", "object");
                if (File.Exists(file))
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }
                scratch.Delete(recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CleanupFailureDoesNotMaskPublishOutcome(bool pushFails, bool diagnosticFails)
    {
        var scratch = Directory.CreateTempSubdirectory("seed-publish-");
        DirectoryInfo? publicationScratch = null;
        using var errors = new StringWriter();
        try
        {
            var cancellation = TestContext.Current.CancellationToken;
            var remote = Path.Combine(scratch.FullName, pushFails ? "unavailable.git" : "destination.git");
            if (!pushFails)
            {
                Assert.Equal(0, (await SeedStore.RunGitAsync(scratch.FullName, ["init", "--bare", remote], cancellation)).ExitCode);
            }
            var store = new SeedStore(remote, githubCredentials: false)
            {
                Cleanup = directory =>
                {
                    publicationScratch = directory;
                    throw new IOException("cleanup failed");
                },
                CleanupErrors = errors
            };
            var seed = Path.Combine(scratch.FullName, SeedStore.FileName);
            using (var file = File.Create(seed))
            using (var gzip = new GZipStream(file, CompressionMode.Compress))
            {
                gzip.Write(File.ReadAllBytes(SeedCodecTests.Fixture("github-seed-v3.json")));
            }
            if (diagnosticFails)
            {
                errors.Dispose();
            }
            var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
            if (pushFails)
            {
                var error = await Assert.ThrowsAsync<SeedGitException>(() =>
                    store.PublishAsync(seed, "", "microsoft/aspire", now, cancellation));
                Assert.Matches("Push outcome unknown for CI seed commit [a-f0-9]{40} on refs/heads/memory/ci-health", error.Message);
            }
            else
            {
                var commit = await store.PublishAsync(seed, "", "microsoft/aspire", now, cancellation);
                Assert.Equal(commit, await store.LookupAsync(cancellation));
            }
            Assert.NotNull(publicationScratch);
            if (!diagnosticFails)
            {
                Assert.Equal($"Warning: could not clean up CI seed publication directory '{publicationScratch.FullName}': cleanup failed{Environment.NewLine}", errors.ToString());
            }
        }
        finally
        {
            if (publicationScratch is not null)
            {
                SeedStore.DeleteScratch(publicationScratch);
            }
            SeedStore.DeleteScratch(scratch);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicPublicationRejectsAnAzureLaneEvenWithAllConfiguredGitHubLanes(bool hasAzureRows)
    {
        var scratch = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"seed-publish-{Guid.NewGuid():N}"));
        try
        {
            var remote = Path.Combine(scratch.FullName, "destination.git");
            var cancellation = TestContext.Current.CancellationToken;
            Assert.Equal(0, (await SeedStore.RunGitAsync(scratch.FullName, ["init", "--bare", remote], cancellation)).ExitCode);
            var store = new SeedStore(remote, githubCredentials: false);
            var config = SeedConfig.Read(SeedCodecTests.Fixture("producer-config.json"));
            var now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
            using var fixture = SeedCodecTests.Compress(File.ReadAllBytes(SeedCodecTests.Fixture("mixed-seed-v3.json")));
            var envelope = SeedCodec.Read(fixture, "microsoft/aspire", now);
            if (!hasAzureRows)
            {
                var records = envelope["state"]!["records"]!.AsArray();
                foreach (var record in records.Where(node => node!["source"]!.GetValue<string>() == "azure-devops").ToArray())
                {
                    records.Remove(record);
                }
                var attempts = envelope["state"]!["evidence"]!["attempts"]!.AsObject();
                foreach (var key in attempts.Select(attempt => attempt.Key).Where(key => key.StartsWith("azure:", StringComparison.Ordinal)).ToArray())
                {
                    attempts.Remove(key);
                }
            }
            var seed = Path.Combine(scratch.FullName, SeedStore.FileName);
            using (var file = File.Create(seed))
            {
                SeedCodec.Write(file, "microsoft/aspire", now, envelope);
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.PublishAsync(seed, "", "microsoft/aspire", now, cancellation, snapshot => Program.RequireConfiguredLanes(config, snapshot)));
            Assert.Equal("Public CI seed publication supports only GitHub Actions populations.", error.Message);
            Assert.Equal("", await store.LookupAsync(cancellation));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
