// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace AnalyzeCiFailure;

/// <summary>Names the source workflow in cause issue titles and bodies.</summary>
/// <remarks>
/// Titles are display-only: cause issues are matched by their <c>ci-failure-cause</c> body marker and stored issue
/// URL, so issues filed under the earlier <c>[CI Failure]</c> and <c>[Main CI Failure]</c> prefixes still match.
/// </remarks>
internal static class WorkflowIssueIdentity
{
    /// <summary>
    /// The bracketed title tag: <c>CI</c> for main and pull-request CI runs, <c>CI release/13.2</c> for servicing
    /// branches, and the catalogue's <c>titleTag</c> for scheduled workflows.
    /// </summary>
    internal static string TitleTag(string? workflowPath, string? branch)
        => ScheduledWorkflowCatalog.EntryForPath(workflowPath) is { } entry ? entry.TitleTag :
            branch is { } name && name != "main" && AspireCiWorkflowConventions.IsTrackedPushBranch(name) ? $"CI {name}" : "CI";

    internal static string DisplayName(string? workflowPath)
        => ScheduledWorkflowCatalog.EntryForPath(workflowPath)?.Name ?? "CI";

    internal static string FilePath(string? workflowPath)
        => workflowPath is { Length: > 0 } path ? path : AspireCiWorkflowConventions.CiWorkflowPath;
}
