// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Projects;

internal static class AppHostServerEnvironment
{
    internal const string SliceVariableName = "Aspire__Slice";
    private const string CliSliceVariableName = "Aspire__CliSlice";

    // The CLI passes a selection to the AppHost as one space-separated value, for example:
    //   Aspire__CliSlice=catalog basket
    // Hosting splits the value on whitespace and commas and selects the union of the named slices.
    internal static string FormatSliceSelection(IReadOnlyList<string> slices) => string.Join(' ', slices);

    internal static void ApplyExplicitSlice(IDictionary<string, string> environment, AppHostProjectContext context)
    {
        if (context.Slices.Count == 0)
        {
            return;
        }

        foreach (var key in environment.Keys.Where(IsSliceSelectionVariable).ToArray())
        {
            environment.Remove(key);
        }

        // Keep the original variable for AppHosts built with an earlier slice implementation.
        // The separate CLI key takes precedence over profile and appsettings defaults.
        var selection = FormatSliceSelection(context.Slices);
        environment[SliceVariableName] = selection;
        environment[CliSliceVariableName] = selection;
    }

    internal static IReadOnlyDictionary<string, string>? GetSdkRunSliceOverrides(
        AppHostProjectContext context,
        IReadOnlyDictionary<string, string>? launchProfileEnvironment)
    {
        if (context.Slices.Count == 0)
        {
            return null;
        }

        var selection = FormatSliceSelection(context.Slices);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SliceVariableName] = selection,
            [CliSliceVariableName] = selection
        };

        // The SDK overlays the profile after inheriting the process environment. Override its
        // exact keys too: .NET configuration folds case and treats ':' and '__' as aliases.
        // Array entries such as Aspire__Slice__0 are blanked so they do not add to the selection.
        if (launchProfileEnvironment is not null)
        {
            foreach (var name in launchProfileEnvironment.Keys)
            {
                if (IsSliceSelectionVariable(name))
                {
                    overrides[name] = IsSelectionKey(name, "aspire:slice") || IsSelectionKey(name, "aspire:clislice")
                        ? selection
                        : string.Empty;
                }
            }
        }

        return overrides;
    }

    internal static bool IsSliceSelectionVariable(string name) =>
        IsSliceNameVariable(name) || IsCliSliceNameVariable(name);

    internal static string? GetSliceOption(IReadOnlyDictionary<string, string> environment, IEnvironment inheritedEnvironment)
    {
        var inherited = inheritedEnvironment.GetEnvironmentVariables().ToArray();
        return HasValue(IsCliSliceNameVariable) || HasValue(IsSliceNameVariable) ? "--slice" : null;

        bool HasValue(Func<string, bool> matches)
        {
            var local = environment.Where(pair => matches(pair.Key)).ToArray();
            return local.Length > 0
                ? local.Any(pair => !string.IsNullOrWhiteSpace(pair.Value))
                : inherited.Any(pair => matches(pair.Name) && !string.IsNullOrWhiteSpace(pair.Value));
        }
    }

    // Matches the key and its configuration array entries in either separator form:
    //   Aspire__Slice, Aspire:Slice, Aspire__Slice__0, Aspire:Slice:1
    private static bool IsSliceNameVariable(string name) => MatchesSelectionKey(name, "aspire:slice");

    private static bool IsCliSliceNameVariable(string name) => MatchesSelectionKey(name, "aspire:clislice");

    private static bool MatchesSelectionKey(string name, string key)
    {
        var normalized = NormalizeKey(name);
        return normalized.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelectionKey(string name, string key) =>
        NormalizeKey(name).Equals(key, StringComparison.OrdinalIgnoreCase);

    internal static void Apply(
        IDictionary<string, string?> environment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        var overridesSlice = overrides.Keys.Any(IsSliceNameVariable);
        var overridesCliSlice = overrides.Keys.Any(IsCliSliceNameVariable);

        // Replace an inherited selection as a whole, including its array entries and aliases,
        // so a stale entry cannot add slices to the explicit selection.
        foreach (var inheritedKey in environment.Keys.Where(key =>
            (overridesSlice && IsSliceNameVariable(key)) || (overridesCliSlice && IsCliSliceNameVariable(key))).ToArray())
        {
            environment.Remove(inheritedKey);
        }

        foreach (var (key, value) in overrides)
        {
            // Overrides can contain several spellings of one key, such as Aspire__Slice and
            // ASPIRE:SLICE. Configuration treats them as one key, so the last spelling wins.
            if (IsSliceSelectionVariable(key))
            {
                var normalizedKey = NormalizeKey(key);
                foreach (var alias in environment.Keys.Where(name =>
                    string.Equals(NormalizeKey(name), normalizedKey, StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    environment.Remove(alias);
                }
            }

            environment[key] = value;
        }
    }

    private static string NormalizeKey(string name) => name.Replace("__", ":", StringComparison.Ordinal);
}
