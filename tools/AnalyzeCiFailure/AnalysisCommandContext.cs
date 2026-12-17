// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace AnalyzeCiFailure;

internal sealed record AnalysisCommandContext(
    string WorkingDirectory,
    TextWriter StandardOutput,
    TextWriter StandardError,
    IReadOnlyDictionary<string, string> EnvironmentOverrides)
{
    // Keep overrides local to the command's async flow so concurrent invocations never
    // have to change the process's console streams, environment, or working directory.
    private static readonly AsyncLocal<AnalysisCommandContext?> s_current = new();

    internal static AnalysisCommandContext? Current
    {
        get => s_current.Value;
        set => s_current.Value = value;
    }

    internal static TextWriter Output => Current?.StandardOutput ?? Console.Out;
    internal static TextWriter Error => Current?.StandardError ?? Console.Error;

    internal static string? GetEnvironmentVariable(string name)
        => Current?.EnvironmentOverrides.GetValueOrDefault(name) ?? Environment.GetEnvironmentVariable(name);
}
