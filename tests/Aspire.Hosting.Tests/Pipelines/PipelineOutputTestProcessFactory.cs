// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Internal;
using Aspire.Hosting.Tests.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Pipelines;

/// <summary>
/// Creates process factories for pipeline output tests.
/// </summary>
internal static class PipelineOutputTestProcessFactory
{
    /// <summary>
    /// Creates a scripted factory that also asserts every launch is a lock-free Git invocation.
    /// </summary>
    internal static TestChildProcessFactory Create(Func<IReadOnlyList<string>, ProcessCaptureResult> capture, Action<IReadOnlyList<string>>? onWaitForExit = null) => new(capture)
    {
        ValidateStartInfo = startInfo =>
        {
            Assert.Equal("git", startInfo.FileName);
            Assert.Equal("0", startInfo.Environment["GIT_OPTIONAL_LOCKS"]);
        },
        OnWaitForExit = onWaitForExit
    };

    /// <summary>
    /// Creates the production factory for tests that run real Git.
    /// </summary>
    internal static IChildProcessFactory CreateSystem() => new HostingChildProcessFactory(NullLogger<HostingChildProcessFactory>.Instance, new TemporaryStorage());
}
