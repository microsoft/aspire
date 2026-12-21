// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Commands;

/// <summary>
/// Ends the current process. A service so that tests, which run commands inside the test host, can
/// replace it: a real exit there would end the whole test run.
/// </summary>
internal interface IProcessExit
{
    void Exit(int exitCode);
}

internal sealed class EnvironmentProcessExit : IProcessExit
{
    public void Exit(int exitCode) => Environment.Exit(exitCode);
}
