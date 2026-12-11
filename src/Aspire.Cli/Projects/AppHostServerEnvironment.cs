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

        foreach (var key in environment.Keys.Where(IsSliceSelectionVariable).ToArray())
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

    internal static bool IsSliceSelectionVariable(string name) =>
        IsSliceVariable(name) || IsCliSliceVariable(name);

    private static bool IsSliceVariable(string name) =>
        IsSliceNameVariable(name) || IsSliceTagVariable(name);

    private static bool IsCliSliceVariable(string name) => IsCliSliceNameVariable(name) || IsCliSliceTagVariable(name);

    private static bool IsCliSliceNameVariable(string name) =>
        name.Equals("Aspire__CliSlice", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(KnownConfigNames.CliSlice, StringComparison.OrdinalIgnoreCase);

    private static bool IsCliSliceTagVariable(string name) =>
        name.Equals("Aspire__CliSliceTag", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(KnownConfigNames.CliSliceTag, StringComparison.OrdinalIgnoreCase);

    internal static string? GetSliceOption(IReadOnlyDictionary<string, string> environment, IEnvironment inheritedEnvironment)
    {
        var inherited = inheritedEnvironment.GetEnvironmentVariables().ToArray();
        return HasValue(IsCliSliceNameVariable) ? "--slice"
            : HasValue(IsCliSliceTagVariable) ? "--slice-tag"
            : HasValue(IsSliceNameVariable) ? "--slice"
            : HasValue(IsSliceTagVariable) ? "--slice-tag"
            : null;

        bool HasValue(Func<string, bool> matches)
        {
            var local = environment.Where(pair => matches(pair.Key)).ToArray();
            return local.Length > 0
                ? local.Any(pair => !string.IsNullOrEmpty(pair.Value))
                : inherited.Any(pair => matches(pair.Name) && !string.IsNullOrEmpty(pair.Value));
        }
    }

    private static bool IsSliceNameVariable(string name) =>
        name.Equals(SliceVariableName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Aspire:Slice", StringComparison.OrdinalIgnoreCase);

    private static bool IsSliceTagVariable(string name) =>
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

        var overridesSlice = overrides.Keys.Any(IsSliceVariable);
        var overridesCliSlice = overrides.Keys.Any(IsCliSliceVariable);
        if (overridesSlice || overridesCliSlice)
        {
            // Replace the inherited selection as a pair, not one key at a time. When the
            // profile supplies both selectors, Hosting must see both to validate them.
            foreach (var inheritedKey in environment.Keys.Where(key =>
                (overridesSlice && IsSliceVariable(key)) || (overridesCliSlice && IsCliSliceVariable(key))).ToArray())
            {
                environment.Remove(inheritedKey);
            }
        }

        foreach (var (key, value) in overrides)
        {
            Func<string, bool>? isAlias = IsSliceNameVariable(key)
                ? IsSliceNameVariable
                : IsSliceTagVariable(key) ? IsSliceTagVariable : null;
            if (isAlias is not null)
            {
                foreach (var alias in environment.Keys.Where(isAlias).ToArray())
                {
                    environment.Remove(alias);
                }
            }

            environment[key] = value;
        }
    }
}
