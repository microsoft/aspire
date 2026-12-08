#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs
#:include Lib/Processes.cs

using System.CommandLine;
using Aspire.PrDocsCheck;

var command = new RootCommand("Prints the release/* branches that exist on microsoft/aspire.dev, sorted.");

command.SetAction(parseResult =>
{
    try
    {
        foreach (var branch in ReleaseBranches.Enumerate())
        {
            Text.WriteLine(Console.Out, branch);
        }

        return 0;
    }
    catch (BranchEnumerationException error)
    {
        Text.WriteLine(Console.Error, $"ERROR: {error.Message}");
        return 1;
    }
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();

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
