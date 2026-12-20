// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.TestUtilities;

/// <summary>
/// Excludes a test from the default test runs when any of the given executables is not on the PATH, by adding
/// the "failing" category that the default filters (--filter-not-trait "category=failing") exclude.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public class RequiresToolsAttribute : TestCategoryBaseAttribute
{
    private readonly string[] _executablesOnPath;

    public RequiresToolsAttribute(string[] executablesOnPath)
    {
        if (executablesOnPath.Length == 0)
        {
            throw new ArgumentException("At least one executable must be provided", nameof(executablesOnPath));
        }

        _executablesOnPath = executablesOnPath;
    }

    public override IList<string> TestCategories
        => _executablesOnPath.All(executable => FileUtil.FindFullPathFromPath(executable) is not null) ? [] : ["failing"];
}
