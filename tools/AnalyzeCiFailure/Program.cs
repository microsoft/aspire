// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Invocation;
using Aspire.TestTools;

namespace AnalyzeCiFailure;

/// <summary>Parses command-line input and dispatches analyzer commands.</summary>
public static class Program
{
    public static Task<int> Main(string[] args) => RunAsync(args, GitHubApiClient.CreateDefault);

    internal static Task<int> RunAsync(string[] args, Func<GitHubApiClient> createGitHubClient)
        => RunAsync(args, createGitHubClient, context: null, CancellationToken.None);

    internal static async Task<int> RunAsync(
        string[] args,
        Func<GitHubApiClient> createGitHubClient,
        AnalysisCommandContext? context,
        CancellationToken cancellationToken)
    {
        AnalysisCommandContext.Current = context;
        // Preserve literal option values and reject @file arguments without reading response files.
        var result = AnalysisCommands.CreateRootCommand(
                createGitHubClient,
                AzureBuildEvidenceClient.CreateLocalClient,
                static () => AzureBuildEvidenceClient.ResolveToken(
                    AnalysisCommandContext.GetEnvironmentVariable(AzureBuildEvidenceClient.TokenVariable),
                    AzureBuildEvidenceClient.ReadAzureCliToken))
            .Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        var exitCode = await result.InvokeAsync(new InvocationConfiguration
        {
            EnableDefaultExceptionHandler = false,
            Output = AnalysisCommandContext.Output,
            Error = AnalysisCommandContext.Error,
        }, cancellationToken);

        return result.Action is ParseErrorAction ? 2 : exitCode;
    }
}
