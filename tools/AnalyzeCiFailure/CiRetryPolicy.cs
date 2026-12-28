// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;

namespace AnalyzeCiFailure;

/// <summary>Describes whether a failed CI run attempt should be retried automatically, and why not.</summary>
/// <param name="RetryNumber">The 1-based retry number when <paramref name="Retry"/> is true.</param>
internal sealed record RetryDecision(bool Retry, int RetryNumber, string Reason);

/// <summary>
/// Decides automatic CI retries from the validated analysis verdict. See the retry policy table in
/// <c>docs/ci/analyze-ci-failure.md</c> for how pull-request and main retries differ.
/// </summary>
internal static class CiRetryPolicy
{
    /// <summary>
    /// Automatic retries per pull-request run. Attempts 1 and 2 may be retried, so attempt 3 is the last automatic
    /// attempt. <c>dispatch-pr-analysis</c> in <c>auto-rerun-transient-ci-failures.yml</c> analyzes attempts up to this
    /// value plus one, and <see cref="PullRequestFallback"/> uses the same cap when no analysis was published.
    /// </summary>
    internal const int MaxPullRequestRetries = 2;

    /// <summary>
    /// Automatic retries per main run. Main retries only infrastructure failures, with the same budget as pull requests.
    /// <c>collect-data</c> in <c>analyze-ci-failure.md</c> analyzes main attempts up to this value plus one, so the final
    /// attempt is analyzed and its causes are recorded.
    /// </summary>
    internal const int MaxMainRetries = 2;

    internal static int MaxRetries(RunScope scope) => scope == RunScope.Main ? MaxMainRetries : MaxPullRequestRetries;

    /// <summary>Describes a retry for step summaries and check runs, such as <c>retried failed jobs (retry 1 of 2)</c>.</summary>
    /// <param name="requested">Whether the rerun was already requested, which selects the past tense.</param>
    internal static string DescribeRetry(RunScope scope, int retryNumber, bool requested) =>
        $"{(requested ? "retried" : "retry")} failed jobs (retry {retryNumber.ToString(CultureInfo.InvariantCulture)} of " +
        $"{MaxRetries(scope).ToString(CultureInfo.InvariantCulture)})";

    internal static RetryDecision Decide(RunScope scope, AnalysisVerdict verdict, int attempt) => scope switch
    {
        RunScope.Main => DecideMain(verdict, attempt),
        _ => DecidePullRequest(verdict, attempt),
    };

    private static RetryDecision DecidePullRequest(AnalysisVerdict verdict, int attempt) => verdict switch
    {
        AnalysisVerdict.CodeIssue => new(false, 0, "The failure is caused by changes in this pull request, so retrying will not fix it."),
        AnalysisVerdict.TransientInfrastructure or AnalysisVerdict.FlakyTest when attempt > MaxPullRequestRetries => AlreadyRetried(MaxPullRequestRetries),
        AnalysisVerdict.TransientInfrastructure or AnalysisVerdict.FlakyTest => new(true, attempt, "The failures appear transient."),
        _ => new(false, 0, "The failures include non-transient problems, so the build is not retried automatically."),
    };

    /// <remarks>
    /// Flaky tests are not retried on main: a retry would hide the flake from the cause history and issues that track
    /// it, and main has no author waiting on the result. Only a <c>transient-infra</c> verdict, which requires every
    /// failed job and test to be an infrastructure failure, is retried.
    /// </remarks>
    private static RetryDecision DecideMain(AnalysisVerdict verdict, int attempt) => verdict switch
    {
        AnalysisVerdict.TransientInfrastructure when attempt > MaxMainRetries => AlreadyRetried(MaxMainRetries),
        AnalysisVerdict.TransientInfrastructure => new(true, attempt, "Every failure is a transient infrastructure failure."),
        AnalysisVerdict.FlakyTest => new(false, 0, "Flaky tests on main are tracked by cause issues instead of being retried."),
        _ => new(false, 0, "The failures include non-infrastructure problems, so the build is not retried automatically."),
    };

    // The attempt number counts manual reruns too, so this doesn't claim every earlier retry was automatic.
    private static RetryDecision AlreadyRetried(int max) =>
        new(false, 0, $"The failed jobs were already retried {max.ToString(CultureInfo.InvariantCulture)} {(max == 1 ? "time" : "times")}.");
}

/// <summary>Reads whether pull-request analysis performs retry and comment effects or only reports its decisions.</summary>
internal static class PullRequestAnalysisMode
{
    internal const string EnvironmentVariable = "CI_PR_ANALYSIS_MODE";

    /// <summary>
    /// Only the explicit value <c>enforce</c> enables PR effects. Any other value keeps shadow mode, where pull-request
    /// runs are analyzed but never retried or commented on automatically.
    /// </summary>
    internal static bool IsEnforced(string? value) => string.Equals(value?.Trim(), "enforce", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEnforced() => IsEnforced(AnalysisCommandContext.GetEnvironmentVariable(EnvironmentVariable));
}
