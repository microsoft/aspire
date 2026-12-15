// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace AnalyzeCiFailure.TestHost;

internal static class GitCommandFixture
{
    internal static async Task<int> RunAsync(string[] args, string scenario)
    {
        await File.AppendAllTextAsync("git-operations.jsonl", JsonSerializer.Serialize(args) + "\n");

        switch (args)
        {
            case ["--no-pager", "-C", _, "add", "--", ..] when scenario == "cancel-during-rev-parse":
            case ["--no-pager", "-C", _, "commit", "-m", _] when scenario == "cancel-during-rev-parse":
                return 0;
            case ["--no-pager", "-C", _, "diff", "--cached", "--name-only"] when scenario == "cancel-during-rev-parse":
                Console.WriteLine("causes/test.json");
                return 0;
            case ["--no-pager", "-C", _, "rev-parse", "HEAD"] when scenario == "cancel-during-rev-parse":
                await File.WriteAllTextAsync("head-started", "");
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    while (!File.Exists("head-released"))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
                    }
                }
                Console.WriteLine("0000000000000000000000000000000000000001");
                return 0;
            case ["--no-pager", "remote", "get-url", "origin"] when scenario is "malformed-reference" or "transport":
                Console.WriteLine("file:///unused-local-remote.git");
                return 0;
            case [.., "ls-remote", "--exit-code", "--heads", _, _] when scenario == "malformed-reference":
                Console.WriteLine("not-a-hash\trefs/heads/memory/ci-failure-analysis");
                return 0;
            case [.., "ls-remote", "--exit-code", "--heads", _, _] when scenario == "transport":
                Console.Error.WriteLine("transport failed: token=git-secret");
                return 128;
            default:
                Console.Error.WriteLine($"Unexpected Git command for {scenario}: {string.Join(' ', args)}");
                return 99;
        }
    }
}
