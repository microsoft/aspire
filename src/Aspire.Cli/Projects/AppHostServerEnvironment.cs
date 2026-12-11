// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting;

namespace Aspire.Cli.Projects;

internal static class AppHostServerEnvironment
{
    internal const string SliceVariableName = "Aspire__Slice";
    internal const string SliceTagVariableName = "Aspire__SliceTag";

    internal static void ApplyExplicitSlice(IDictionary<string, string> environment, AppHostProjectContext context)
    {
        if (context.Slice is null && context.SliceTag is null)
        {
            return;
        }

        foreach (var key in environment.Keys.Where(IsSliceVariable).ToArray())
        {
            environment.Remove(key);
        }

        // Keep the original variable for AppHosts built with an earlier slice implementation.
        // The separate CLI keys take precedence over profile and appsettings defaults.
        if (context.Slice is { } slice)
        {
            environment[SliceVariableName] = slice;
        }
        if (context.SliceTag is { } tag)
        {
            environment[SliceTagVariableName] = tag;
        }
        environment[KnownConfigNames.CliSlice.Replace(":", "__", StringComparison.Ordinal)] = context.Slice ?? string.Empty;
        environment[KnownConfigNames.CliSliceTag.Replace(":", "__", StringComparison.Ordinal)] = context.SliceTag ?? string.Empty;
    }

    internal static bool IsSliceVariable(string name) =>
        name.Equals(SliceVariableName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Aspire:Slice", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(SliceTagVariableName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Aspire:SliceTag", StringComparison.OrdinalIgnoreCase);

    internal static void Apply(
        IDictionary<string, string?> environment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        foreach (var (key, value) in overrides)
        {
            if (IsSliceVariable(key))
            {
                // Environment names can differ by case or use ':' instead of '__', but .NET
                // configuration folds them into one key. Remove inherited spellings before
                // setting the profile or CLI selection.
                foreach (var inheritedKey in environment.Keys
                    .Where(IsSliceVariable)
                    .ToArray())
                {
                    environment.Remove(inheritedKey);
                }
            }

            environment[key] = value;
        }
    }
}
