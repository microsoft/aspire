// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting;

namespace Aspire.Cli.Projects;

internal static class AppHostServerEnvironment
{
    internal static void ApplyExplicitSlice(IDictionary<string, string> environment, AppHostProjectContext context)
    {
        if (context.Slices.Count > 0)
        {
            // Launch settings can have case-sensitive keys even when the process environment does not.
            var comparer = StringComparers.CurrentOSEnvironmentVariableName;
            foreach (var name in environment.Keys.Where(name => name != KnownConfigNames.SliceSelection &&
                comparer.Equals(name, KnownConfigNames.SliceSelection)).ToArray())
            {
                environment.Remove(name);
            }

            environment[KnownConfigNames.SliceSelection] = string.Join(' ', context.Slices);
        }
    }

    // Detects a selection for launches that replace the inherited selection as a whole whenever the
    // launch environment sets any spelling of a key (see Apply). Used for AppHost server launches.
    internal static string? GetSliceOption(IReadOnlyDictionary<string, string> environment, IEnvironment inheritedEnvironment)
    {
        var local = environment.Where(pair => IsSliceNameVariable(pair.Key)).ToArray();
        var hasSelection = local.Length > 0
            ? local.Any(pair => IsSelector(pair.Key, pair.Value))
            : inheritedEnvironment.GetEnvironmentVariables().Any(pair => IsSliceNameVariable(pair.Name) && IsSelector(pair.Name, pair.Value));
        return hasSelection ? "--slice" : null;
    }

    // Detects a selection for launches that overlay each layer on the inherited environment one
    // variable at a time, as dotnet run does with launch-profile variables:
    // https://github.com/dotnet/sdk/blob/b30a646cb33f3f2699335778e9edf23ef27f461c/src/Cli/dotnet/Commands/Run/CommonRunHelpers.cs#L204-L223
    // A later layer only replaces the same variable name, so inherited Aspire__Slice__0=catalog
    // survives a profile's Aspire__Slice="". Other spellings of a key also survive; they are all
    // checked because configuration does not define which spelling wins.
    internal static string? GetOverlaidSliceOption(IEnvironment inheritedEnvironment, params IReadOnlyDictionary<string, string>[] layers)
    {
        // Environment variable names are case-insensitive only on Windows.
        var effective = new Dictionary<string, string?>(
            inheritedEnvironment.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (name, value) in inheritedEnvironment.GetEnvironmentVariables())
        {
            if (IsSliceNameVariable(name))
            {
                effective[name] = value;
            }
        }

        foreach (var layer in layers)
        {
            foreach (var (name, value) in layer)
            {
                if (IsSliceNameVariable(name))
                {
                    effective[name] = value;
                }
            }
        }

        return effective.Any(pair => IsSelector(pair.Key, pair.Value)) ? "--slice" : null;
    }

    // Detects a selection passed as AppHost arguments, which the command-line configuration provider
    // reads after environment variables. It accepts these forms:
    //   Aspire:Slice=catalog  --Aspire:Slice=catalog  /Aspire:Slice=catalog
    //   --Aspire:Slice catalog  /Aspire:Slice catalog  --Aspire:Slice:0=catalog
    // See https://learn.microsoft.com/dotnet/core/extensions/configuration-providers#command-line-configuration-provider.
    // An argument can't remove an environment selection, so callers check both sources.
    internal static string? GetDefaultArgumentSliceOption(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var prefixLength = argument.StartsWith("--", StringComparison.Ordinal) ? 2 : argument.StartsWith('/') ? 1 : 0;
            var key = argument[prefixLength..];
            var separator = key.IndexOf('=');
            string value;
            if (separator >= 0)
            {
                value = key[(separator + 1)..];
                key = key[..separator];
            }
            else if (prefixLength > 0 && i + 1 < arguments.Count)
            {
                value = arguments[++i];
            }
            else
            {
                continue;
            }

            if (IsSliceNameVariable(key) && IsSelector(key, value))
            {
                return "--slice";
            }
        }

        return null;
    }

    // A scalar selects slices only when it contains names. Any indexed key, such as
    // Aspire__Slice__0, counts as a selection even when empty: slice-aware Hosting rejects it,
    // and an AppHost that predates slices must not silently start every resource.
    private static bool IsSelector(string name, string? value) =>
        !NormalizeKey(name).Equals("Aspire:Slice", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(value);

    // Matches the key and its indexed or nested children in either separator form:
    //   Aspire__Slice, Aspire:Slice, Aspire__Slice__0, Aspire:Slice:1
    internal static bool IsSliceNameVariable(string name)
    {
        var normalized = NormalizeKey(name);
        return normalized.Equals("Aspire:Slice", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("Aspire:Slice:", StringComparison.OrdinalIgnoreCase);
    }

    internal static void Apply(
        IDictionary<string, string?> environment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        // Replace an inherited selection as a whole, including its indexed entries and aliases,
        // so a stale ambient entry cannot reach the AppHost alongside the launch selection.
        if (overrides.Keys.Any(IsSliceNameVariable))
        {
            foreach (var inheritedKey in environment.Keys.Where(IsSliceNameVariable).ToArray())
            {
                environment.Remove(inheritedKey);
            }
        }

        foreach (var (key, value) in overrides)
        {
            // Overrides can contain several spellings of one key, such as Aspire__Slice and
            // ASPIRE:SLICE. Configuration treats them as one key, so the last spelling wins.
            if (IsSliceNameVariable(key))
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
