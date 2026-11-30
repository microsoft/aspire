// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Utils;

public class RestoreProgressTargetsTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void GetOrCreateTargetsFile_ReusesExistingFileWithoutRewriting()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cacheDirectory = new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "cache"));

        var path = RestoreProgressTargets.GetOrCreateTargetsFile(cacheDirectory, NullLogger.Instance);

        Assert.NotNull(path);
        Assert.Equal(RestoreProgressTargets.Content, File.ReadAllText(path));

        // A newer timestamp on an imported file makes MSBuild recompile, so a second build must reuse the file as is.
        var lastWriteTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, lastWriteTime);

        var secondPath = RestoreProgressTargets.GetOrCreateTargetsFile(cacheDirectory, NullLogger.Instance);

        Assert.Equal(path, secondPath);
        Assert.Equal(lastWriteTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }
}
