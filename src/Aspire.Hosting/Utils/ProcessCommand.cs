// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Utils;

/// <summary>
/// Describes process launch and termination policy independently of input and output presentation.
/// </summary>
/// <param name="executablePath">The executable path or command name to launch.</param>
internal sealed class ProcessCommand(string executablePath)
{
    /// <summary>
    /// Gets the executable path or command name to launch.
    /// </summary>
    public string ExecutablePath { get; } = executablePath;

    /// <summary>
    /// Gets argument tokens passed without shell parsing for direct executable launches.
    /// Windows .cmd/.bat commands use a command-shell shim.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// Gets the child working directory, or <see langword="null"/> to inherit the current directory.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets the variables overlaid on the inherited or cleared child environment.
    /// </summary>
    public IDictionary<string, string> EnvironmentVariables { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets whether to inherit the parent environment before applying overrides. Defaults to <see langword="true"/>.
    /// </summary>
    public bool InheritEnvironmentVariables { get; init; } = true;

    /// <summary>
    /// Gets whether to resolve command names through PATH before launch. Defaults to <see langword="false"/>.
    /// </summary>
    public bool ResolveExecutablePath { get; init; }

    /// <summary>
    /// Gets whether abort terminates the entire process tree. Defaults to <see langword="true"/>.
    /// </summary>
    public bool KillEntireProcessTree { get; init; } = true;

}
