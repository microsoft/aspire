#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs
#:include Lib/SafeOutputTarget.cs

using System.CommandLine;
using Aspire.PrDocsCheck;

var agentOutputOption = new Option<string>("--agent-output") { Required = true, Description = "gh-aw canonical agent output (agent_output.json)." };
var rawSafeOutputsOption = new Option<string>("--raw-safe-outputs") { Required = true, Description = "gh-aw raw safe-output JSONL (safeoutputs.jsonl)." };
var githubOutputOption = new Option<string>("--github-output") { Required = true, Description = "GitHub Actions output file; receives branch=<target>." };
var expectedSourcePrNumberOption = new Option<string>("--expected-source-pr-number") { Required = true, Description = "PR number that triggered the run." };

var command = new RootCommand("Resolves and cross-checks the aspire.dev base branch for the create_pull_request safe output.")
{
    agentOutputOption,
    rawSafeOutputsOption,
    githubOutputOption,
    expectedSourcePrNumberOption,
};

command.SetAction(parseResult =>
{
    try
    {
        var payload = SafeOutputTarget.LoadPayload(parseResult.GetRequiredValue(agentOutputOption));
        var rawSafeOutputs = SafeOutputTarget.LoadRawSafeOutputs(parseResult.GetRequiredValue(rawSafeOutputsOption));
        var expected = SafeOutputTarget.ParseExpectedSourcePrNumber(parseResult.GetRequiredValue(expectedSourcePrNumberOption));
        var branch = SafeOutputTarget.Resolve(payload, expected, rawSafeOutputs);
        File.AppendAllText(parseResult.GetRequiredValue(githubOutputOption), $"branch={branch}\n");
        return 0;
    }
    catch (SafeOutputTargetException error)
    {
        Text.WriteLine(Console.Error, $"ERROR: {error.Message}");
        return 1;
    }
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();
