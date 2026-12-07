// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Maui.Utilities;

/// <summary>
/// Describes the outcome of a MAUI prerequisite check.
/// </summary>
internal enum MauiPrerequisiteCheckStatus
{
    /// <summary>The prerequisite was found.</summary>
    Available,

    /// <summary>The probe succeeded and the prerequisite is definitively absent, so the resource must not start.</summary>
    Missing,

    /// <summary>The probe itself failed, so the check cannot tell whether the prerequisite is present.</summary>
    Inconclusive
}

/// <summary>
/// Describes the result of a MAUI prerequisite check.
/// </summary>
internal sealed record MauiPrerequisiteCheckResult(MauiPrerequisiteCheckStatus Status, string? Details = null)
{
    public static MauiPrerequisiteCheckResult Available { get; } = new(MauiPrerequisiteCheckStatus.Available);

    public bool IsAvailable => Status == MauiPrerequisiteCheckStatus.Available;

    public static MauiPrerequisiteCheckResult Missing(string details) => new(MauiPrerequisiteCheckStatus.Missing, details);

    public static MauiPrerequisiteCheckResult Inconclusive(string details) => new(MauiPrerequisiteCheckStatus.Inconclusive, details);
}