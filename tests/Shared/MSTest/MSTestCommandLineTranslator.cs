// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;

namespace Aspire.Tests.MSTest;

/// <summary>
/// Translates the xUnit v3 Microsoft.Testing.Platform filter options used throughout the repository's
/// build, CI and Helix infrastructure into the single <c>--filter</c> expression understood by MSTest.
/// </summary>
/// <remarks>
/// <para>
/// CI composes command lines such as:
/// <code>
/// Project.Tests.exe --filter-not-trait "category=failing" --filter-not-trait "quarantined=true"
///                   --filter-not-trait "outerloop=true" --filter-class "Aspire.Foo.BarTests" --report-trx
/// </code>
/// MSTest rejects the <c>--filter-*</c> options with "Unknown option" (exit code 5), so they are rewritten to:
/// <code>
/// --filter "(ClassName=Aspire.Foo.BarTests)&amp;TestCategory!=failing&amp;TestCategory!=quarantined&amp;TestCategory!=outerloop"
/// </code>
/// </para>
/// <para>
/// The xUnit semantics are preserved: filters of the same kind are ORed, different kinds are ANDed, and
/// every negative filter is an additional exclusion. See
/// https://xunit.net/docs/getting-started/v3/microsoft-testing-platform and
/// https://learn.microsoft.com/dotnet/core/testing/selective-unit-tests?pivots=mstest for both syntaxes.
/// </para>
/// <para>
/// Traits map to MSTest test categories (see the attributes in Aspire.TestUtilities.MSTest):
/// <c>category=X</c> becomes <c>TestCategory=X</c>, <c>name=true</c> becomes <c>TestCategory=name</c>,
/// and any other <c>name=value</c> becomes <c>TestCategory=name:value</c>.
/// </para>
/// <para>
/// xUnit only supports a leading and/or trailing <c>*</c> wildcard. The MSTest filter language has no
/// prefix or suffix operator, so wildcard patterns become a "contains" (<c>~</c>) match on the remaining text.
/// </para>
/// </remarks>
internal static class MSTestCommandLineTranslator
{
    private const string FilterOption = "--filter";

    private enum FilterKind
    {
        Class,
        Method,
        Namespace,
        Trait,
    }

    public static string[] Translate(string[] args)
    {
        var includes = new Dictionary<FilterKind, List<string>>();
        var excludes = new List<string>();
        var existingFilters = new List<string>();
        var result = new List<string>(args.Length);

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!TryParseOption(arg, out var name, out var inlineValue))
            {
                result.Add(arg);
                continue;
            }

            var values = new List<string>();
            if (inlineValue is not null)
            {
                values.Add(inlineValue);
            }
            else
            {
                // MTP options accept one or more values; they continue until the next option.
                while (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    values.Add(args[++i]);
                }
            }

            if (name == FilterOption)
            {
                existingFilters.AddRange(values);
                continue;
            }

            var (kind, negate) = name switch
            {
                "--filter-class" => (FilterKind.Class, false),
                "--filter-not-class" => (FilterKind.Class, true),
                "--filter-method" => (FilterKind.Method, false),
                "--filter-not-method" => (FilterKind.Method, true),
                "--filter-namespace" => (FilterKind.Namespace, false),
                "--filter-not-namespace" => (FilterKind.Namespace, true),
                "--filter-trait" => (FilterKind.Trait, false),
                "--filter-not-trait" => (FilterKind.Trait, true),
                _ => throw new InvalidOperationException($"Unexpected option '{name}'."),
            };

            foreach (var value in values)
            {
                if (negate)
                {
                    excludes.Add(ToCondition(kind, value, negate: true));
                }
                else
                {
                    if (!includes.TryGetValue(kind, out var list))
                    {
                        includes[kind] = list = [];
                    }

                    list.Add(ToCondition(kind, value, negate: false));
                }
            }
        }

        var clauses = new List<string>();
        clauses.AddRange(existingFilters.Select(static f => $"({f})"));
        foreach (var kind in Enum.GetValues<FilterKind>())
        {
            if (includes.TryGetValue(kind, out var conditions))
            {
                clauses.Add($"({string.Join('|', conditions)})");
            }
        }

        clauses.AddRange(excludes);

        if (clauses.Count > 0)
        {
            result.Add(FilterOption);
            result.Add(string.Join('&', clauses));
        }

        return [.. result];
    }

    private static bool TryParseOption(string arg, out string name, out string? inlineValue)
    {
        name = string.Empty;
        inlineValue = null;

        if (!arg.StartsWith("--filter", StringComparison.Ordinal))
        {
            return false;
        }

        // Accept both "--option value" and "--option=value"/"--option:value".
        var separator = arg.IndexOfAny(['=', ':']);
        var candidate = separator < 0 ? arg : arg[..separator];
        if (candidate is not (FilterOption
            or "--filter-class" or "--filter-not-class"
            or "--filter-method" or "--filter-not-method"
            or "--filter-namespace" or "--filter-not-namespace"
            or "--filter-trait" or "--filter-not-trait"))
        {
            return false;
        }

        name = candidate;
        inlineValue = separator < 0 ? null : arg[(separator + 1)..];
        return true;
    }

    private static string ToCondition(FilterKind kind, string value, bool negate)
    {
        string property;
        string match;
        var contains = false;

        switch (kind)
        {
            case FilterKind.Trait:
                property = "TestCategory";
                match = TraitToCategory(value);
                break;

            case FilterKind.Namespace:
                // Every test in the namespace has a fully qualified name starting with "Namespace.".
                property = "FullyQualifiedName";
                match = value.Trim('*').TrimEnd('.') + ".";
                contains = true;
                break;

            default:
                // MSTest's Name property is the display name, which includes the arguments of data-driven rows
                // ("Method (1,2)"), so methods are matched on the fully qualified name "Namespace.Class.Method"
                // that every row shares. "*.MethodName" therefore becomes "FullyQualifiedName~.MethodName".
                property = kind == FilterKind.Class ? "ClassName" : "FullyQualifiedName";
                contains = value.Contains('*');
                match = value.Trim('*');
                break;
        }

        var op = (contains, negate) switch
        {
            (false, false) => "=",
            (false, true) => "!=",
            (true, false) => "~",
            (true, true) => "!~",
        };

        return $"{property}{op}{Escape(match)}";
    }

    private static string TraitToCategory(string trait)
    {
        var separator = trait.IndexOf('=');
        if (separator < 0)
        {
            return trait;
        }

        var name = trait[..separator];
        var value = trait[(separator + 1)..];

        if (string.Equals(name, "category", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ? name : $"{name}:{value}";
    }

    private static string Escape(string value)
    {
        // These characters are operators in the MSTest filter language and must be escaped with '\'.
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
