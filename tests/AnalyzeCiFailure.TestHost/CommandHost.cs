// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace AnalyzeCiFailure.TestHost;

/// <summary>Exercises argument parsing across the CLI process boundary without network access.</summary>
public static class CommandHost
{
    public const string GitScenarioVariable = "ANALYZE_CI_FAILURE_TEST_GIT_SCENARIO";

    public static Task<int> Main(string[] args)
        => Environment.GetEnvironmentVariable(GitScenarioVariable) is { } scenario
            ? GitCommandFixture.RunAsync(args, scenario)
            : RunAnalyzerAsync(args);

    private static Task<int> RunAnalyzerAsync(string[] args)
        => Program.RunAsync(
            args,
            () => throw new InvalidOperationException("Command boundary tests must not use a GitHub client."));
}
