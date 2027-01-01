// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;

namespace Aspire.Dashboard.Extensions;

internal static class HealthBucketExtensions
{
    /// <summary>
    /// Gets the key of the bucket's label in <see cref="Resources.Resources"/>.
    /// </summary>
    public static string GetLabelKey(this HealthBucket status) => status switch
    {
        HealthBucket.Attention => nameof(Resources.Resources.HomeNeedsAttentionLabel),
        HealthBucket.Pending => nameof(Resources.Resources.HomePendingLabel),
        HealthBucket.Running => nameof(Resources.Resources.HomeRunningLabel),
        HealthBucket.Finished => nameof(Resources.Resources.HomeFinishedLabel),
        HealthBucket.NotStarted => nameof(Resources.Resources.HomeNotStartedLabel),
        HealthBucket.Unknown => nameof(Resources.Resources.HomeUnknownLabel),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
