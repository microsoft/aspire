// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Text.RegularExpressions;
using Aspire.TestTools;

namespace CiHealth;

internal sealed class SeedStore(string remote, bool githubCredentials)
{
    internal const string Ref = "refs/heads/memory/ci-health";
    internal const string FileName = "ci-health-seed.json.gz";

    internal Action<DirectoryInfo> Cleanup { get; init; } = DeleteScratch;
    internal TextWriter CleanupErrors { get; init; } = Console.Error;

    public async Task<string> LookupAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            ProcessResult result;
            try
            {
                result = await RunGitAsync(Environment.CurrentDirectory,
                    ["ls-remote", "--exit-code", "--refs", "--", remote, Ref], timeout.Token).ConfigureAwait(false);
            }

            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                if (attempt != 0)
                {
                    throw new TimeoutException("CI seed branch lookup timed out.");
                }
                Console.Error.WriteLine("Retrying CI seed branch lookup once after timeout.");
                continue;
            }
            catch (Win32Exception) when (attempt == 0)
            {
                Console.Error.WriteLine("Retrying CI seed branch lookup once after Git failed to start.");
                continue;
            }

            if (result.ExitCode == 0)
            {
                var parts = result.Output.TrimEnd('\r', '\n').Split('\t');
                if (parts is [var sha, Ref] && IsHead(sha))
                {
                    return sha;
                }
                throw new InvalidDataException("Git returned an unexpected CI seed branch reference.");
            }
            // Only a successful ls-remote with no matching ref authorizes a bootstrap.
            if (result.ExitCode == 2 && result.Output.Length == 0)
            {
                return "";
            }
            if (attempt != 0)
            {
                throw GitFailure("look up the CI seed branch", result);
            }
            Console.Error.WriteLine($"Retrying CI seed branch lookup once after Git exited {result.ExitCode}.");
        }
    }

    internal async Task<string> ResolveSeedRepositoryAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(workingDirectory, ["remote", "get-url", "--", remote], cancellationToken).ConfigureAwait(false);
        var value = result.ExitCode == 0 ? result.Output.Trim() : remote;
        // Resolve the fetch URL, not a separately configured push URL. GitHub
        // clone URLs include https://github.com/owner/repo.git and git@github.com:owner/repo.git.
        var match = Regex.Match(value, @"\A(?:https://github\.com/|ssh://git@github\.com/|git@github\.com:)(?<repository>[a-z0-9-]+/[a-z0-9_.-]+)/?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!match.Success)
        {
            throw new InvalidDataException("Reading a published seed requires a GitHub.com fetch remote.");
        }
        var repository = match.Groups["repository"].Value;
        return repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repository[..^4] : repository;
    }

    public async Task<string> PublishAsync(string file, string expectedHead, string repository, DateTimeOffset now,
        CancellationToken cancellationToken, Action<System.Text.Json.Nodes.JsonObject>? validateIdentity = null)
    {
        if (expectedHead.Length != 0 && !IsHead(expectedHead))
        {
            throw new ArgumentException("Expected head must be empty or a full commit SHA.", nameof(expectedHead));
        }
        var scratch = Directory.CreateTempSubdirectory("ci-health-publish-");
        try
        {
            // Git hashes the same copy we validate, not a subsequently reopened input file.
            var seed = Path.Combine(scratch.FullName, FileName);
            using (var input = File.OpenRead(file))
            {
                using var snapshot = SeedCodec.ReadBounded(input, SeedCodec.MaxCompressedBytes);
                var envelope = SeedCodec.Read(snapshot, repository, now);
                validateIdentity?.Invoke(envelope);
                await File.WriteAllBytesAsync(seed, snapshot.GetBuffer().AsMemory(0, (int)snapshot.Length), cancellationToken).ConfigureAwait(false);
            }
            var destination = await ResolveRemoteAsync(cancellationToken).ConfigureAwait(false);
            async Task<string> GitAsync(params string[] args)
            {
                var result = await RunGitAsync(scratch.FullName, args, cancellationToken).ConfigureAwait(false);
                return result.ExitCode == 0 ? result.Output.Trim() : throw GitFailure(args[0], result);
            }

            // Use a fresh object store and index so the caller's checkout and
            // staged files cannot influence the parentless one-file commit.
            await GitAsync("init", "--object-format=sha1").ConfigureAwait(false);
            var blob = await GitAsync("hash-object", "-w", "--", FileName).ConfigureAwait(false);
            await GitAsync("update-index", "--add", "--cacheinfo", $"100644,{blob},{FileName}").ConfigureAwait(false);
            var tree = await GitAsync("write-tree").ConfigureAwait(false);
            var commit = await GitAsync("-c", "user.name=github-actions[bot]",
                "-c", "user.email=41898282+github-actions[bot]@users.noreply.github.com",
                "commit-tree", tree, "-m", "Refresh GitHub CI health seed").ConfigureAwait(false);
            string[] credentials = githubCredentials
                ? ["-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential"] : [];
            ProcessResult push;
            try
            {
                push = await RunGitAsync(scratch.FullName,
                    [.. credentials, "push", $"--force-with-lease={Ref}:{expectedHead}", "--", destination, $"{commit}:{Ref}"], cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new SeedGitException(UnknownPushOutcome(commit, "Git push was interrupted"));
            }
            if (push.ExitCode != 0)
            {
                if (push.Error.Contains("stale info", StringComparison.Ordinal))
                {
                    throw new SeedGitException("The remote CI seed ref no longer matches the captured lease.");
                }
                // Git can lose the acknowledgement after the server updates the ref.
                throw new SeedGitException(UnknownPushOutcome(commit, $"Git exited {push.ExitCode}"));
            }
            return commit;
        }
        finally
        {
            try
            {
                Cleanup(scratch);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Neither cleanup nor a broken diagnostic stream may hide the push outcome.
                try
                {
                    CleanupErrors.WriteLine($"Warning: could not clean up CI seed publication directory '{scratch.FullName}': {ex.Message}");
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException)
                {
                }
            }
        }
    }

    internal static void DeleteScratch(DirectoryInfo scratch)
    {
        // Git object files are read-only on Windows, where recursive deletion otherwise fails.
        // Include hidden entries such as .git, but do not traverse links outside the scratch tree.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var entry in scratch.EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        scratch.Delete(recursive: true);
    }

    private async Task<string> ResolveRemoteAsync(CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(Environment.CurrentDirectory, ["remote", "get-url", "--push", "--", remote], cancellationToken).ConfigureAwait(false);
        var value = result.ExitCode == 0 ? result.Output.Trim() : remote;
        if (githubCredentials)
        {
            var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.Host != "github.com" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                uri.Fragment.Length != 0 || uri.Port != 443 || string.IsNullOrEmpty(repository) ||
                (uri.AbsolutePath != $"/{repository}" && uri.AbsolutePath != $"/{repository}.git"))
            {
                throw new InvalidDataException("Actions publication requires the current GitHub repository's HTTPS remote.");
            }
            return value;
        }
        return Directory.Exists(value) ? Path.GetFullPath(value) : value;
    }

    internal static bool IsHead(string value) =>
        Regex.IsMatch(value, @"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static Task<ProcessResult> RunGitAsync(string directory, string[] args, CancellationToken cancellationToken) =>
        ProcessRunner.RunAsync("git", ["--no-pager", .. args], directory,
            new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" }, cancellationToken: cancellationToken);

    private static string UnknownPushOutcome(string commit, string reason) =>
        $"Push outcome unknown for CI seed commit {commit} on {Ref}: {reason}. Check the remote ref before retrying.";

    // Git stderr can contain credential-bearing URLs or helper output.
    private static SeedGitException GitFailure(string operation, ProcessResult result) =>
        new($"Could not {operation}: Git exited {result.ExitCode}.");
}

internal sealed class SeedGitException(string message) : IOException(message);
