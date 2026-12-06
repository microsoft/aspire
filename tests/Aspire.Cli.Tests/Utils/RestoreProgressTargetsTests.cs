// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;
using Aspire.Shared.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Utils;

public class RestoreProgressTargetsTests
{
    [Fact]
    public void CreateTargetsFile_WritesBackdatedFileThatIsDeletedOnDispose()
    {
        var targetsFile = RestoreProgressTargets.CreateTargetsFile(TestTemporaryStorage.Create(), NullLogger.Instance);

        Assert.NotNull(targetsFile);
        using (targetsFile)
        {
            Assert.Equal(RestoreProgressTargets.Content, File.ReadAllText(targetsFile.Path));

            // A newer timestamp on an imported file makes MSBuild recompile, so a fresh file must be backdated.
            Assert.Equal(RestoreProgressTargets.LastWriteTimeUtc, File.GetLastWriteTimeUtc(targetsFile.Path));
        }

        Assert.False(File.Exists(targetsFile.Path));
    }
}
