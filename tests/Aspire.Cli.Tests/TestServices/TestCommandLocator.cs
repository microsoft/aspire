// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Utils;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// Reports every command as installed unless it is listed in <see cref="MissingCommands"/>, so tests do not depend
/// on the tools on the machine's PATH.
/// </summary>
internal sealed class TestCommandLocator : ICommandLocator
{
    public HashSet<string> MissingCommands { get; init; } = [];

    public string? FindCommand(string command)
        => MissingCommands.Contains(command) ? null : Path.Combine("test-bin", command);
}
