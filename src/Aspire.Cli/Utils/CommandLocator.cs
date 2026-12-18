// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Utils;

/// <summary>
/// Finds commands on PATH. Tests substitute it to decide which tools are installed without changing the
/// process PATH.
/// </summary>
internal interface ICommandLocator
{
    /// <summary>
    /// Returns the full path of <paramref name="command"/>, or <see langword="null"/> when it is not on PATH.
    /// </summary>
    string? FindCommand(string command);
}

internal sealed class PathCommandLocator : ICommandLocator
{
    public string? FindCommand(string command) => PathLookupHelper.FindFullPathFromPath(command);
}
