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

        // Replace every spelling of the scalar keys. Indexed keys such as Aspire__Slice__0 stay so
        // Hosting rejects the unsupported array shape the same way on every launch path; the SDK
        // launch path cannot remove launch-profile variables, only override their values.
        foreach (var key in environment.Keys.Where(IsScalarSelectionVariable).ToArray())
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
        if (launchProfileEnvironment is not null)
        {
            foreach (var name in launchProfileEnvironment.Keys.Where(IsScalarSelectionVariable))
            {
                overrides[name] = selection;
            }
        }

        return overrides;
    }

    internal static bool IsSliceSelectionVariable(string name) =>
        IsSliceNameVariable(name) || IsCliSliceNameVariable(name);

    // Detects a selection for launches that replace the inherited selection as a whole whenever the
    // launch environment sets any spelling of a key (see Apply). Used for AppHost server launches.
    internal static string? GetSliceOption(IReadOnlyDictionary<string, string> environment, IEnvironment inheritedEnvironment)
    {
        var inherited = inheritedEnvironment.GetEnvironmentVariables().ToArray();
        return HasSelector(IsCliSliceNameVariable) || HasSelector(IsSliceNameVariable) ? "--slice" : null;

        bool HasSelector(Func<string, bool> matches)
        {
            var local = environment.Where(pair => matches(pair.Key)).ToArray();
            return local.Length > 0
                ? local.Any(pair => IsSelector(pair.Key, pair.Value))
                : inherited.Any(pair => matches(pair.Name) && IsSelector(pair.Name, pair.Value));
        }
    }

    // Detects a selection for launches that overlay each layer on the inherited environment one
    // variable at a time, as dotnet run does with launch-profile variables:
    // https://github.com/dotnet/sdk/blob/b30a646cb33f3f2699335778e9edf23ef27f461c/src/Cli/dotnet/Commands/Run/CommonRunHelpers.cs#L204-L223
    // A later layer only replaces the same variable name, so inherited Aspire__Slice__0=catalog
    // survives a profile's Aspire__Slice="". Other spellings of a key also survive; they are all
    // checked because configuration does not define which spelling wins.
    internal static string? GetOverlaidSliceOption(IEnvironment inheritedEnvironment, params IReadOnlyDictionary<string, string>?[] layers)
    {
        // Environment variable names are case-insensitive only on Windows.
        var effective = new Dictionary<string, string?>(
            inheritedEnvironment.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (name, value) in inheritedEnvironment.GetEnvironmentVariables())
        {
            if (IsSliceSelectionVariable(name))
            {
                effective[name] = value;
            }
        }

        foreach (var layer in layers)
        {
            foreach (var (name, value) in layer ?? new Dictionary<string, string>())
            {
                if (IsSliceSelectionVariable(name))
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
    internal static string? GetArgumentSliceOption(IReadOnlyList<string> arguments) =>
        ReadConfigurationArguments(arguments).Any(pair => IsSliceSelectionVariable(pair.Key) && IsSelector(pair.Key, pair.Value))
            ? "--slice"
            : null;

    // Aspire:CliSlice belongs to the CLI. Command-line configuration overrides the environment, so
    // any spelling of it in the AppHost arguments, even an empty one, would replace --slice.
    internal static bool SetsCliSlice(IReadOnlyList<string> arguments) =>
        ReadConfigurationArguments(arguments).Any(pair => IsCliSliceNameVariable(pair.Key));

    private static IEnumerable<KeyValuePair<string, string>> ReadConfigurationArguments(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var hasPrefix = argument.StartsWith("--", StringComparison.Ordinal) || argument.StartsWith('/');
            var key = argument.StartsWith("--", StringComparison.Ordinal) ? argument[2..] : hasPrefix ? argument[1..] : argument;
            var separator = key.IndexOf('=');
            if (separator >= 0)
            {
                yield return new(key[..separator], key[(separator + 1)..]);
            }
            else if (hasPrefix && i + 1 < arguments.Count)
            {
                yield return new(key, arguments[++i]);
            }
        }
    }

    // A scalar selects slices only when it contains names. Any indexed key, such as
    // Aspire__Slice__0, counts as a selection even when empty: slice-aware Hosting rejects it,
    // and an AppHost that predates slices must not silently start every resource.
    private static bool IsSelector(string name, string? value) =>
        !IsScalarSelectionVariable(name) || !string.IsNullOrWhiteSpace(value);

    // Matches the key and its indexed or nested children in either separator form:
    //   Aspire__Slice, Aspire:Slice, Aspire__Slice__0, Aspire:Slice:1
    private static bool IsSliceNameVariable(string name) => MatchesSelectionKey(name, "aspire:slice");

    private static bool IsCliSliceNameVariable(string name) => MatchesSelectionKey(name, "aspire:clislice");

    private static bool IsScalarSelectionVariable(string name) =>
        IsSelectionKey(name, "aspire:slice") || IsSelectionKey(name, "aspire:clislice");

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

        // Replace an inherited selection as a whole, including its indexed entries and aliases,
        // so a stale ambient entry cannot reach the AppHost alongside the launch selection.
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
