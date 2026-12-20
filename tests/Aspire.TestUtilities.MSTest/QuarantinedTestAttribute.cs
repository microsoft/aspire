// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.TestUtilities;

/// <summary>
/// Marks a test as quarantined. Quarantined tests are excluded from the default test runs and executed by the
/// quarantine workflow through the "quarantined=true" trait filter, which maps to this test category.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Assembly)]
public sealed class QuarantinedTestAttribute(string? reason = null) : TestCategoryBaseAttribute
{
    public string? Reason { get; } = reason;

    public override IList<string> TestCategories { get; } = ["quarantined"];
}
