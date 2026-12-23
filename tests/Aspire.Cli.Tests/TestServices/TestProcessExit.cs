// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Commands;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// Records the exit request instead of ending the process. Commands run inside the test host, so a real
/// exit would end the whole run. A command that fails to unwind still fails its test through the test's
/// own timeout.
/// </summary>
internal sealed class TestProcessExit : IProcessExit
{
    private readonly TaskCompletionSource<int> _exitCode = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the first exit code requested.</summary>
    public Task<int> ExitCode => _exitCode.Task;

    public void Exit(int exitCode) => _exitCode.TrySetResult(exitCode);
}
