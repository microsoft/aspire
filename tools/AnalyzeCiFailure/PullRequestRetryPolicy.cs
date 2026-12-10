// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;

namespace AnalyzeCiFailure;

/// <summary>Describes whether a failed pull-request run attempt should be retried automatically, and why not.</summary>
/// <param name="RetryNumber">The 1-based retry number when <paramref name="Retry"/> is true.</param>
internal sealed record RetryDecision(bool Retry, int RetryNumber, string Reason);

/// <summary>Decides automatic pull-request retries from the validated analysis verdict.</summary>
internal static class PullRequestRetryPolicy
{
    /// <summary>
    /// Automatic retries per run. Attempts 1 and 2 may be retried, so attempt 3 is the last automatic attempt.
    /// This matches <c>defaultMaxRunAttempt</c> in <c>.github/workflows/auto-rerun/common.js</c>, and
    /// <c>dispatch-pr-analysis</c> in <c>auto-rerun-transient-ci-failures.yml</c> analyzes attempts up to this value plus one.
    /// </summary>
    internal const int MaxAutomaticRetries = 2;

    internal static RetryDecision Decide(AnalysisVerdict verdict, int attempt) => verdict switch
    {
        AnalysisVerdict.CodeIssue => new(false, 0, "The failure is caused by changes in this pull request, so retrying will not fix it."),
        AnalysisVerdict.TransientInfrastructure or AnalysisVerdict.FlakyTest when attempt > MaxAutomaticRetries =>
            new(false, 0, $"The failed jobs were already retried automatically {MaxAutomaticRetries.ToString(CultureInfo.InvariantCulture)} times."),
        AnalysisVerdict.TransientInfrastructure or AnalysisVerdict.FlakyTest => new(true, attempt, "The failures appear transient."),
        _ => new(false, 0, "The failures include non-transient problems, so the build is not retried automatically."),
    };
}

/// <summary>Reads whether pull-request analysis performs retry and comment effects or only reports its decisions.</summary>
internal static class PullRequestAnalysisMode
{
    internal const string EnvironmentVariable = "CI_PR_ANALYSIS_MODE";

    /// <summary>
    /// Only the explicit value <c>enforce</c> enables PR effects. Any other value, including an unset repository
    /// variable, keeps shadow mode, where the existing auto-rerun workflow still owns PR retries.
    /// </summary>
    internal static bool IsEnforced(string? value) => string.Equals(value?.Trim(), "enforce", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEnforced() => IsEnforced(Environment.GetEnvironmentVariable(EnvironmentVariable));
}
