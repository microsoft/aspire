// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;

namespace Aspire.Cli.Tests.Utils;

public class WindowsDirectoryIdentityTests
{
    [Theory]
    [InlineData(@"C:\", 259, @"C:\")]
    [InlineData(@"C:\", 260, @"\\?\C:\")]
    [InlineData(@"\\server\share\", 260, @"\\?\UNC\server\share\")]
    [InlineData(@"\\?\C:\", 260, @"\\?\C:\")]
    [InlineData(@"\\.\C:\", 260, @"\\.\C:\")]
    [InlineData(@"\??\C:\", 260, @"\??\C:\")]
    public void CreateFilePathHandlesLongPathsWithoutChangingDevicePaths(string root, int pathLength, string expectedRoot)
    {
        var suffix = new string('a', 130) + @"\" + new string('b', pathLength - root.Length - 131);
        Assert.Equal(expectedRoot + suffix, WindowsDirectoryIdentity.GetWin32Path(root + suffix));
    }
}
