// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.PrDocsCheck;

internal sealed class BranchEnumerationException(string message) : Exception(message);

/// <summary>Enumerates <c>release/*</c> branches on microsoft/aspire.dev through the GitHub API.</summary>
internal static class ReleaseBranches
{
    public static List<string> Enumerate(ProcessRunner? run = null)
    {
        run ??= Processes.Run;
        // Query aspire.dev directly rather than local remote-tracking refs: the PR checkout
        // configures origin for microsoft/aspire, so its refs say nothing about aspire.dev.
        var result = run(
            "gh",
            ["api", "--paginate", "/repos/microsoft/aspire.dev/branches?per_page=100", "--jq", """.[].name | select(startswith("release/"))"""]);
        if (result.ExitCode != 0)
        {
            var detail = result.StandardError.Trim();
            throw new BranchEnumerationException(
                detail.Length > 0 ? detail : "Could not enumerate microsoft/aspire.dev branches.");
        }

        return [.. Text.SplitLines(result.StandardOutputText)
            .Select(line => line.Trim())
            .Where(branch => branch.StartsWith("release/", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }
}

internal sealed partial class Cli
{
    /// <summary>Overridable for tests that must not touch the network.</summary>
    public ProcessRunner RunProcess { get; init; } = Processes.Run;

    /// <summary><c>enumerate-release-branches.cs</c>: prints aspire.dev release/* branches, sorted.</summary>
    public int RunEnumerateReleaseBranches(IReadOnlyList<string> args)
    {
        if (args.Count != 0)
        {
            WriteLine(StandardError, "ERROR: No arguments are supported.");
            return Usage;
        }

        try
        {
            foreach (var branch in ReleaseBranches.Enumerate(RunProcess))
            {
                WriteLine(StandardOutput, branch);
            }
        }
        catch (BranchEnumerationException error)
        {
            WriteLine(StandardError, $"ERROR: {error.Message}");
            return Failure;
        }

        return Success;
    }
}
