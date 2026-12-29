// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace CiHealth.Tests;

public class WorkflowPolicyTests
{
    [Fact]
    public void ManualPublishRequiresExactDefaultRefAndScheduleCannotRebuild()
    {
        Program.ValidateActionsRef(true, false, "schedule", "refs/heads/main", null, "microsoft/aspire");
        Program.ValidateActionsRef(true, true, "workflow_dispatch", "refs/heads/main", "main", "microsoft/aspire");
        Assert.Throws<SeedUsageException>(() => Program.ValidateActionsRef(true, false, "workflow_dispatch",
            "refs/heads/topic/main", "main", "microsoft/aspire"));
        Assert.Throws<SeedUsageException>(() => Program.ValidateActionsRef(true, false, "workflow_dispatch",
            "refs/tags/main", "main", "microsoft/aspire"));
        Assert.Throws<SeedUsageException>(() => Program.ValidateActionsRef(true, true, "schedule",
            "refs/heads/main", null, "microsoft/aspire"));
    }
}
