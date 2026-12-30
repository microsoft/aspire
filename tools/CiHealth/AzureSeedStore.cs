// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace CiHealth;

internal sealed class AzureSeedStore(string remote) : IDisposable
{
    internal const string Remote = "https://dev.azure.com/dnceng/internal/_git/microsoft-aspire";
    internal const string FileName = "ci-health-azure.json.gz";
    private const string Ref = SeedStore.Ref;
    private const string RemoteName = "azure-ci-health";
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("azure-ci-health-");
    private readonly Func<string, string[], CancellationToken, Task<ProcessResult>> _runGit = SeedStore.RunGitAsync;

    internal AzureSeedStore(string remote, Func<string, string[], CancellationToken, Task<ProcessResult>> runGit)
        : this(remote) => _runGit = runGit;

    internal Func<Task>? BeforePush { get; init; }

    public async Task InitializeAsync(CancellationToken token)
    {
        await GitAsync(token, "init", "--object-format=sha1").ConfigureAwait(false);
        await GitAsync(token, "remote", "add", RemoteName, remote).ConfigureAwait(false);
        await RequireSingleDestinationAsync(push: false, token).ConfigureAwait(false);
        await RequireSingleDestinationAsync(push: true, token).ConfigureAwait(false);
    }

    public async Task<string> LookupAsync(CancellationToken token)
    {
        var result = await RunGitAsync(
            ["ls-remote", "--exit-code", "--refs", RemoteName, Ref], token).ConfigureAwait(false);
        if (result.ExitCode == 2 && result.Output.Length == 0)
        {
            return "";
        }
        if (result.ExitCode != 0)
        {
            throw new SeedGitException($"Azure CI health branch lookup failed: Git exited {result.ExitCode}.");
        }
        return result.Output.TrimEnd('\r', '\n').Split('\t') is [var head, Ref] && SeedStore.IsHead(head)
            ? head : throw new InvalidDataException("Unexpected Azure CI health branch reference.");
    }

    public async Task<string?> LatestReleaseAsync(CancellationToken token)
    {
        var text = await GitAsync(token, "ls-remote", "--refs", RemoteName, "refs/heads/release/*").ConfigureAwait(false);
        var branches = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
            line.TrimEnd('\r').Split('\t') is [var sha, var reference] && SeedStore.IsHead(sha) &&
            reference.StartsWith("refs/heads/release/", StringComparison.Ordinal)
                ? reference["refs/heads/".Length..] : throw new InvalidDataException("Unexpected Azure release branch reference."));
        return AzureSnapshot.LatestRelease(branches);
    }

    public async Task<JsonObject?> ReadAsync(string expectedHead, DateTimeOffset now, CancellationToken token)
    {
        if (expectedHead.Length == 0)
        {
            return null;
        }
        if (!SeedStore.IsHead(expectedHead))
        {
            throw new SeedUsageException("Expected Azure head must be empty or a full commit SHA.");
        }
        await GitAsync(token, "fetch", "--no-tags", "--depth=1", RemoteName, Ref).ConfigureAwait(false);
        if (await GitAsync(token, "rev-parse", "FETCH_HEAD").ConfigureAwait(false) != expectedHead)
        {
            throw new SeedGitException("The Azure CI health branch changed after its head was captured. Collect again.");
        }
        var blob = $"{expectedHead}:{FileName}";
        var size = await GitAsync(token, "cat-file", "-s", blob).ConfigureAwait(false);
        if (!long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length > SeedCodec.MaxCompressedBytes)
        {
            throw new InvalidDataException("Existing Azure CI snapshot exceeds the compressed size limit.");
        }
        var path = Path.Combine(_scratch.FullName, FileName);
        var result = await ProcessRunner.RunAsync("git", ["--no-pager", "cat-file", "blob", blob], _scratch.FullName,
            outputFile: path, cancellationToken: token).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new SeedGitException($"Could not read the Azure CI health snapshot blob: Git exited {result.ExitCode}.");
        }
        using var input = File.OpenRead(path);
        return AzureSnapshot.Read(input, now);
    }

    public async Task<string> PublishAsync(string file, string expectedHead, string repositoryId, DateTimeOffset now, CancellationToken token)
    {
        byte[] payload;
        JsonObject snapshot;
        DateTimeOffset cutoff;
        using (var input = File.OpenRead(file))
        using (var bounded = SeedCodec.ReadBounded(input, SeedCodec.MaxCompressedBytes))
        {
            snapshot = AzureSnapshot.Read(bounded, now);
            if (SeedValidation.Number(snapshot, "schema_version") != AzureSnapshot.Version)
            {
                throw new InvalidDataException($"Azure publication requires a current schema-{AzureSnapshot.Version} snapshot. Collect again.");
            }
            cutoff = SeedValidation.Timestamp(snapshot, "collected_at");
            AzureSnapshot.RequireNoPostCutoffTransitions(snapshot, cutoff);
            payload = bounded.ToArray();
        }
        if (await LookupAsync(token).ConfigureAwait(false) != expectedHead)
        {
            throw new SeedGitException("The Azure CI health branch no longer matches the captured lease. Collect again.");
        }
        var prior = await ReadAsync(expectedHead, now, token).ConfigureAwait(false);
        if (prior is not null && SeedValidation.Number(prior, "schema_version") == AzureSnapshot.Version &&
            AzureSnapshot.ReadReleaseDiscovery(prior).RepositoryId != repositoryId)
        {
            throw new InvalidDataException("The existing Azure snapshot belongs to a different pipeline repository.");
        }
        if (prior is not null && cutoff <= SeedValidation.Timestamp(prior, "collected_at"))
        {
            throw new InvalidDataException("An Azure CI health publication must advance the snapshot cutoff.");
        }
        var release = await LatestReleaseAsync(token).ConfigureAwait(false);
        if (AzureSnapshot.ReadReleaseDiscovery(snapshot) != new AzureReleaseDiscovery(repositoryId, release))
        {
            throw new InvalidDataException("The Azure release selection changed or the snapshot has unexpected lanes. Collect again.");
        }

        if (expectedHead.Length != 0)
        {
            // Keep unrelated files and make the previous snapshot reachable by history.
            await GitAsync(token, "read-tree", expectedHead).ConfigureAwait(false);
        }
        await File.WriteAllBytesAsync(Path.Combine(_scratch.FullName, FileName), payload, token).ConfigureAwait(false);
        var blob = await GitAsync(token, "hash-object", "-w", "--no-filters", "--", FileName).ConfigureAwait(false);
        await GitAsync(token, "update-index", "--add", "--cacheinfo", $"100644,{blob},{FileName}").ConfigureAwait(false);
        var tree = await GitAsync(token, "write-tree").ConfigureAwait(false);
        string[] parent = expectedHead.Length == 0 ? [] : ["-p", expectedHead];
        var commit = await GitAsync(token, ["-c", "user.name=CI health", "-c", "user.email=ci-health@localhost",
            "commit-tree", tree, .. parent, "-m", "Refresh Azure CI health snapshot"]).ConfigureAwait(false);
        if (BeforePush is not null)
        {
            await BeforePush().ConfigureAwait(false);
        }
        await RequireSingleDestinationAsync(push: true, token).ConfigureAwait(false);
        try
        {
            var result = await RunGitAsync(
                ["push", $"--force-with-lease={Ref}:{expectedHead}", "--", RemoteName, $"{commit}:{Ref}"], token).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new SeedGitException(result.Error.Contains("stale info", StringComparison.Ordinal)
                    ? "The Azure CI health branch no longer matches the captured lease. Collect again."
                    : $"Azure CI health push exited {result.ExitCode} for {commit}. Check the remote ref before retrying.");
            }
            if (await LookupAsync(token).ConfigureAwait(false) != commit)
            {
                throw new SeedGitException($"Azure CI health commit {commit} is not the current remote head after push.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new SeedGitException($"Could not verify Azure CI health commit {commit} after push began. Check the remote ref before retrying.");
        }
        return commit;
    }

    private async Task RequireSingleDestinationAsync(bool push, CancellationToken token)
    {
        // Git can push to every configured push URL, but get-url defaults to showing only the first.
        string[] options = push ? ["--push"] : [];
        var result = await RunGitAsync(["remote", "get-url", "--all", .. options, RemoteName], token).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new SeedGitException($"Could not verify the Azure CI health Git destination: Git exited {result.ExitCode}.");
        }
        if (result.Output != remote + "\n" && result.Output != remote + "\r\n")
        {
            throw new InvalidDataException("Git must resolve exactly one Azure CI health destination matching the configured URL.");
        }
    }

    private async Task<string> GitAsync(CancellationToken token, params string[] args)
    {
        var result = await RunGitAsync(args, token).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Output.Trim() :
            throw new SeedGitException($"Azure CI health Git {args[0]} failed: Git exited {result.ExitCode}.");
    }

    private Task<ProcessResult> RunGitAsync(string[] args, CancellationToken token) =>
        _runGit(_scratch.FullName, ["-c", "http.followRedirects=false", .. args], token);

    public void Dispose()
    {
        try
        {
            SeedStore.DeleteScratch(_scratch);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not remove the Azure CI health scratch directory: {error.GetType().Name}.");
        }
    }
}
