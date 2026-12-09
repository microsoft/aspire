// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Projects;

internal static class AppHostServerEnvironment
{
    internal const string SliceVariableName = "Aspire__Slice";
    internal const string SliceTagVariableName = "Aspire__SliceTag";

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
