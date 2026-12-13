// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Aspire.Localization.Analyzers;

/// <summary>
/// A matched sink: its display name, such as <c>CommandResults.Failure(errorMessage)</c>, and when it renders
/// Spectre.Console markup.
/// </summary>
internal sealed class HardcodedTextSink(string name, bool alwaysRendersMarkup, int markupParameterOrdinal)
{
    public string Name { get; } = name;

    /// <summary>
    /// The text is always rendered as markup.
    /// </summary>
    public bool AlwaysRendersMarkup { get; } = alwaysRendersMarkup;

    /// <summary>
    /// The position of a <see cref="bool"/> parameter, such as <c>allowMarkup</c>, that turns markup on for the call,
    /// or -1 when there isn't one. It's a position rather than a name because implementations and overrides can
    /// rename the parameter.
    /// </summary>
    public int MarkupParameterOrdinal { get; } = markupParameterOrdinal;
}

/// <summary>
/// The set of user-facing API members whose string inputs are shown to people. Loaded from the
/// <c>HardcodedTextSinks.txt</c> additional file so the list can grow without changing the analyzer.
/// </summary>
internal sealed class HardcodedTextSinkCatalog
{
    public const string FileName = "HardcodedTextSinks.txt";

    private const string MarkupOption = "markup";
    private const string MarkupParameterOptionPrefix = "markup=";

    // Types are matched by their namespace-qualified name without generic arguments, for example
    // "Aspire.Hosting.ResourceBuilderExtensions" or "Aspire.Hosting.ApplicationModel.IResourceBuilder".
    private static readonly SymbolDisplayFormat s_typeNameFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    // Stands in for "not a sink" because ConcurrentDictionary.GetOrAdd can't cache a null result.
    private static readonly HardcodedTextSink s_notASink = new(string.Empty, alwaysRendersMarkup: false, markupParameterOrdinal: -1);

    // Key: "<type>|<member>".
    private readonly Dictionary<string, Entry> _entries;
    private readonly HashSet<string> _memberNames;

    // Sink lookups repeat for every call site of the same API, so cache the answer per symbol.
    private readonly ConcurrentDictionary<ISymbol, HardcodedTextSink> _cache = new(SymbolEqualityComparer.Default);

    private readonly Exclusions _exclusions;

    private HardcodedTextSinkCatalog(Dictionary<string, Entry> entries, Exclusions exclusions)
    {
        _entries = entries;
        _exclusions = exclusions;
        _memberNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in entries.Keys)
        {
            _memberNames.Add(key.Substring(key.IndexOf('|') + 1));
        }
    }

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>
    /// The parsed entries, used by tests to check that every listed member still exists.
    /// </summary>
    internal IEnumerable<(string TypeName, string MemberName, IReadOnlyCollection<string>? Parameters)> Entries
    {
        get
        {
            foreach (var entry in _entries)
            {
                var separator = entry.Key.IndexOf('|');
                yield return (entry.Key.Substring(0, separator), entry.Key.Substring(separator + 1), entry.Value.Parameters);
            }
        }
    }

    public static HardcodedTextSinkCatalog Load(IEnumerable<AdditionalText> additionalFiles, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var exclusions = new Exclusions();
        foreach (var file in additionalFiles)
        {
            if (!string.Equals(Path.GetFileName(file.Path), FileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = file.GetText(cancellationToken);
            if (text is not null)
            {
                Parse(text, entries, exclusions);
            }
        }

        return new HardcodedTextSinkCatalog(entries, exclusions);
    }

    public static HardcodedTextSinkCatalog Parse(string text)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var exclusions = new Exclusions();
        Parse(SourceText.From(text), entries, exclusions);
        return new HardcodedTextSinkCatalog(entries, exclusions);
    }

    /// <summary>
    /// Whether a source file is excluded by a <c>!file</c> line. Paths are compared by suffix with '/' separators,
    /// so <c>src/Aspire.Cli/Commands/RenderCommand.cs</c> matches wherever the repository is checked out.
    /// </summary>
    public bool IsExcludedFile(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath) || _exclusions.Files.Count == 0)
        {
            return false;
        }

        var normalized = filePath!.Replace('\\', '/');
        foreach (var file in _exclusions.Files)
        {
            if (normalized.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase) || string.Equals(normalized, file, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether reported text is excluded by a <c>!text</c> or <c>!text-prefix</c> line. Leading and trailing
    /// whitespace is ignored, so indented command examples match.
    /// </summary>
    public bool IsExcludedText(string text)
    {
        var trimmed = text.Trim();
        if (_exclusions.Texts.Contains(trimmed))
        {
            return true;
        }

        foreach (var prefix in _exclusions.TextPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Each non-comment line names one sink. Examples:
    //   Aspire.Hosting.ApplicationModel.CommandResults.Failure(errorMessage)        method parameter, any overload
    //   Aspire.Hosting.IInteractionService.PromptConfirmationAsync(title, message)  several parameters
    //   Aspire.Hosting.ApplicationModel.ResourceCommandAnnotation..ctor(displayName) constructor parameter
    //   Aspire.Hosting.ApplicationModel.CommandOptions.Description                  property assignment
    //   Aspire.Cli.Interaction.IInteractionService.DisplayMarkupLine(markup); markup  always renders Spectre markup
    //   Aspire.Cli.Interaction.IInteractionService.DisplayError(errorMessage); markup=allowMarkup
    //                                                     renders markup when the call passes allowMarkup: true
    // Lines starting with '!' exclude findings that aren't text people need translated:
    //   !file src/Aspire.Cli/Commands/RenderCommand.cs   every finding in a file
    //   !text nix profile upgrade aspire-cli              reported text equal to this, ignoring surrounding spaces
    //   !text-prefix [[DEBUG]]                            reported text starting with this
    // '#' starts a comment. Malformed lines are ignored rather than failing the build.
    private static void Parse(SourceText text, Dictionary<string, Entry> entries, Exclusions exclusions)
    {
        foreach (var textLine in text.Lines)
        {
            var line = textLine.ToString();
            var commentIndex = line.IndexOf('#');
            if (commentIndex >= 0)
            {
                line = line.Substring(0, commentIndex);
            }

            var trimmedLine = line.Trim();
            if (trimmedLine.StartsWith("!", StringComparison.Ordinal))
            {
                exclusions.Add(trimmedLine);
                continue;
            }

            var alwaysRendersMarkup = false;
            string? markupParameter = null;
            var optionsIndex = line.IndexOf(';');
            if (optionsIndex >= 0)
            {
                foreach (var rawOption in line.Substring(optionsIndex + 1).Split(','))
                {
                    var option = rawOption.Trim();
                    if (string.Equals(option, MarkupOption, StringComparison.Ordinal))
                    {
                        alwaysRendersMarkup = true;
                    }
                    else if (option.StartsWith(MarkupParameterOptionPrefix, StringComparison.Ordinal) && option.Length > MarkupParameterOptionPrefix.Length)
                    {
                        markupParameter = option.Substring(MarkupParameterOptionPrefix.Length).Trim();
                    }
                }

                line = line.Substring(0, optionsIndex);
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            HashSet<string>? parameters = null;
            var memberPath = line;
            var openParen = line.IndexOf('(');
            if (openParen >= 0)
            {
                var closeParen = line.LastIndexOf(')');
                if (closeParen < openParen)
                {
                    continue;
                }

                memberPath = line.Substring(0, openParen).Trim();
                parameters = new HashSet<string>(StringComparer.Ordinal);
                foreach (var parameter in line.Substring(openParen + 1, closeParen - openParen - 1).Split(','))
                {
                    var name = parameter.Trim();
                    if (name.Length > 0)
                    {
                        parameters.Add(name);
                    }
                }

                if (parameters.Count == 0)
                {
                    continue;
                }
            }

            string typeName;
            string memberName;
            if (memberPath.EndsWith("..ctor", StringComparison.Ordinal))
            {
                typeName = memberPath.Substring(0, memberPath.Length - "..ctor".Length);
                memberName = ".ctor";
            }
            else
            {
                var lastDot = memberPath.LastIndexOf('.');
                if (lastDot <= 0 || lastDot == memberPath.Length - 1)
                {
                    continue;
                }

                typeName = memberPath.Substring(0, lastDot);
                memberName = memberPath.Substring(lastDot + 1);
            }

            var key = typeName + "|" + memberName;
            if (entries.TryGetValue(key, out var existing) && existing.Parameters is not null && parameters is not null)
            {
                existing.Parameters.UnionWith(parameters);
                existing.AlwaysRendersMarkup |= alwaysRendersMarkup;
                existing.MarkupParameter ??= markupParameter;
            }
            else
            {
                entries[key] = new Entry(parameters, alwaysRendersMarkup, markupParameter);
            }
        }
    }

    /// <summary>
    /// Returns the sink when the parameter belongs to a configured member.
    /// </summary>
    public HardcodedTextSink? GetSink(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method || !_memberNames.Contains(method.Name))
        {
            return null;
        }

        var result = _cache.GetOrAdd(parameter.OriginalDefinition, _ => FindParameterSink(method, parameter.Ordinal) ?? s_notASink);
        return ReferenceEquals(result, s_notASink) ? null : result;
    }

    /// <summary>
    /// Returns the sink when the property is a configured member.
    /// </summary>
    public HardcodedTextSink? GetSink(IPropertySymbol property)
    {
        if (!_memberNames.Contains(property.Name))
        {
            return null;
        }

        var result = _cache.GetOrAdd(property.OriginalDefinition, _ => FindPropertySink(property) ?? s_notASink);
        return ReferenceEquals(result, s_notASink) ? null : result;
    }

    private HardcodedTextSink? FindParameterSink(IMethodSymbol method, int ordinal)
    {
        // Implementations and overrides inherit the user-facing contract of the configured member even when they
        // rename the parameter, so match the configured member's parameter at the same position.
        foreach (var candidate in GetCandidates(method))
        {
            if (!_entries.TryGetValue(GetKey(candidate), out var entry) || entry.Parameters is null || ordinal >= candidate.Parameters.Length)
            {
                continue;
            }

            var parameterName = candidate.Parameters[ordinal].Name;
            if (entry.Parameters.Contains(parameterName))
            {
                var memberName = candidate.MethodKind == MethodKind.Constructor ? candidate.ContainingType.Name : candidate.ContainingType.Name + "." + candidate.Name;
                var markupOrdinal = entry.MarkupParameter is null ? -1 : candidate.Parameters.FirstOrDefault(p => p.Name == entry.MarkupParameter)?.Ordinal ?? -1;
                return new HardcodedTextSink(memberName + "(" + parameterName + ")", entry.AlwaysRendersMarkup, markupOrdinal);
            }
        }

        return null;
    }

    private HardcodedTextSink? FindPropertySink(IPropertySymbol property)
    {
        foreach (var candidate in GetCandidates(property))
        {
            if (_entries.TryGetValue(GetKey(candidate), out var entry) && entry.Parameters is null)
            {
                return new HardcodedTextSink(candidate.ContainingType.Name + "." + candidate.Name, entry.AlwaysRendersMarkup, markupParameterOrdinal: -1);
            }
        }

        return null;
    }

    private static IEnumerable<IMethodSymbol> GetCandidates(IMethodSymbol method)
    {
        // Extension methods called with instance syntax arrive in reduced form; the catalog names the declaration.
        method = (method.ReducedFrom ?? method).OriginalDefinition;

        var chain = new List<IMethodSymbol>();
        for (var current = method; current is not null; current = current.OverriddenMethod?.OriginalDefinition)
        {
            chain.Add(current);
        }

        // An override inherits the interface mapping of the base method it overrides, so check the interfaces
        // implemented by every method in the chain, not only the most derived one.
        return chain.Concat(chain.SelectMany(GetImplementedInterfaceMembers));
    }

    private static IEnumerable<IPropertySymbol> GetCandidates(IPropertySymbol property)
    {
        property = property.OriginalDefinition;

        var chain = new List<IPropertySymbol>();
        for (var current = property; current is not null; current = current.OverriddenProperty?.OriginalDefinition)
        {
            chain.Add(current);
        }

        return chain.Concat(chain.SelectMany(GetImplementedInterfaceMembers));
    }

    private static IEnumerable<T> GetImplementedInterfaceMembers<T>(T member) where T : class, ISymbol
    {
        var containingType = member.ContainingType;
        if (containingType is null || containingType.TypeKind == TypeKind.Interface)
        {
            yield break;
        }

        foreach (var @interface in containingType.AllInterfaces)
        {
            foreach (var interfaceMember in @interface.GetMembers(member.Name))
            {
                if (interfaceMember is T typedMember &&
                    SymbolEqualityComparer.Default.Equals(containingType.FindImplementationForInterfaceMember(interfaceMember)?.OriginalDefinition, member))
                {
                    yield return (T)typedMember.OriginalDefinition;
                }
            }
        }

        // Explicit interface implementations aren't matched here: they can only be called through the
        // interface, so the call site already binds to the configured interface member.
    }

    private static string GetKey(ISymbol member) => member.ContainingType.ToDisplayString(s_typeNameFormat) + "|" + member.Name;

    private sealed class Exclusions
    {
        public List<string> Files { get; } = [];

        public HashSet<string> Texts { get; } = new(StringComparer.Ordinal);

        public List<string> TextPrefixes { get; } = [];

        public void Add(string line)
        {
            var separator = line.IndexOf(' ');
            if (separator < 0)
            {
                return;
            }

            var value = line.Substring(separator + 1).Trim();
            if (value.Length == 0)
            {
                return;
            }

            switch (line.Substring(0, separator))
            {
                case "!file":
                    Files.Add(value.Replace('\\', '/').TrimStart('/'));
                    break;
                case "!text":
                    Texts.Add(value);
                    break;
                case "!text-prefix":
                    TextPrefixes.Add(value);
                    break;
            }
        }
    }

    private sealed class Entry(HashSet<string>? parameters, bool alwaysRendersMarkup, string? markupParameter)
    {
        // Parameter names for methods and constructors, or null for properties.
        public HashSet<string>? Parameters { get; } = parameters;

        public bool AlwaysRendersMarkup { get; set; } = alwaysRendersMarkup;

        public string? MarkupParameter { get; set; } = markupParameter;
    }
}
