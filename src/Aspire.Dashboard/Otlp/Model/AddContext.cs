// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Otlp.Model;

public sealed class AddContext
{
    public int FailureCount { get; set; }
    public int SuccessCount { get; set; }

    /// <summary>
    /// Gets or sets how many of the failures are items a recording dropped because of its size budget.
    /// </summary>
    internal int DroppedCount { get; set; }

    /// <summary>
    /// Gets or sets how many of the failures are spans that are already stored, which exporters send again on a retry.
    /// </summary>
    internal int DuplicateCount { get; set; }

    /// <summary>
    /// Gets how many items failed because they can't be stored: they are invalid, of an unsupported kind, or past a limit.
    /// </summary>
    internal int RejectedCount => FailureCount - DroppedCount - DuplicateCount;
}
