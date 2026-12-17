// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property ManagePackageVersionsCentrally=false
#:package Microsoft.AspNetCore.Razor.Language@6.0.36
#:package Microsoft.CodeAnalysis.CSharp@5.9.0

using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Intermediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

const string DashboardPath = "src/Aspire.Dashboard";
const string Rule = "DashboardHardcodedText";
const string Usage = "Usage (from the repository root): dotnet run eng/scripts/report-dashboard-hardcoded-text.cs -- [--baseline <file>] [--fail-on-new] [--write-baseline <file>]";

string? baselinePath = null;
string? writeBaselinePath = null;
var failOnNew = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--fail-on-new")
    {
        failOnNew = true;
    }
    else if (args[i] is "--baseline" or "--write-baseline" &&
        i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
    {
        if (args[i++] == "--baseline")
        {
            baselinePath = args[i];
        }
        else
        {
            writeBaselinePath = args[i];
        }
    }
    else
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}

if (failOnNew && baselinePath is null)
{
    Console.Error.WriteLine("--fail-on-new requires --baseline.");
    return 2;
}

var dashboard = Path.GetFullPath(DashboardPath);
if (!Directory.Exists(dashboard))
{
    Console.Error.WriteLine($"Dashboard hardcoded text report could not run: expected {DashboardPath} in the current directory.");
    return 2;
}

try
{
    return Report(dashboard, baselinePath, writeBaselinePath, failOnNew);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
{
    Console.Error.WriteLine($"Dashboard hardcoded text report could not run: {error.Message}");
    return 2;
}

static int Report(string dashboard, string? baselinePath, string? writeBaselinePath, bool failOnNew)
{
    var engine = RazorProjectEngine.Create(RazorConfiguration.Default, RazorProjectFileSystem.Create(dashboard), builder =>
    {
        // Later phases combine tags and text into rendered markup. Keep the original nodes and source spans.
        while (builder.Phases[^1] is not IRazorIntermediateNodeLoweringPhase)
        {
            builder.Phases.RemoveAt(builder.Phases.Count - 1);
        }
    });
    var displayAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "title", "label", "placeholder", "alt", "text",
        "aria-label", "aria-description", "aria-roledescription", "aria-valuetext", "AriaLabel", "AccessibleLabel",
        "AdditionalText", "CaptureType", "CheckedTitle", "Description", "DetailsTitle", "FallbackTitle", "Header", "Markdown", "Message", "MobileToolbarButtonText",
        "NameColumnTitle", "NoLogsMessage", "PartialText", "PauseCaptureType", "PluralText", "SingularText", "TextVisualizerTitle",
        "Tooltip", "TooltipText", "UncheckedTitle", "ValueColumnTitle", "ValueDescription",
        // app-tooltips.js shows these values as tooltip text. data-tooltip-content is an element ID, so it isn't listed.
        "data-tooltip", "data-tooltip-option"
    };
    // These names are display text only on these components. Elsewhere, Value or ResourceName is often an ID or a form value.
    var componentDisplayAttributes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
    {
        ["ExceptionDetails"] = new(StringComparer.OrdinalIgnoreCase) { "ExceptionText" },
        ["GridValue"] = new(StringComparer.OrdinalIgnoreCase) { "Value", "ValueToVisualize" },
        ["OverviewStatusCard"] = new(StringComparer.OrdinalIgnoreCase) { "TelemetrySourceName" },
        ["TelemetrySourceOverview"] = new(StringComparer.OrdinalIgnoreCase) { "DisplayName" },
        ["TerminalView"] = new(StringComparer.OrdinalIgnoreCase) { "ResourceName", "WindowResourceName" },
    };
    var fileCount = 0;
    var filesWithParseErrors = 0;
    var filesWithFindings = 0;
    var findingCount = 0;
    var baseline = baselinePath is null ? [] : ReadBaseline(baselinePath);
    var counts = new Dictionary<BaselineKey, int>();
    var newFindings = 0;
    foreach (var file in FindFiles(dashboard, "*.razor").Order(StringComparer.Ordinal))
    {
        var path = Path.GetRelativePath(Directory.GetCurrentDirectory(), file).Replace(Path.DirectorySeparatorChar, '/');
        var source = File.ReadAllText(file);
        var document = engine.Process(RazorSourceDocument.Create(source, path), FileKinds.GetFileKindFromFilePath(path), [], []);
        var errors = document.GetSyntaxTree().Diagnostics.Where(d => d.Severity == RazorDiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
        {
            foreach (var error in errors)
            {
                Console.Error.WriteLine(error);
            }

            filesWithParseErrors++;
            continue;
        }

        var findings = new List<Finding>();
        Visit(document.GetDocumentIntermediateNode());
        fileCount++;
        if (findings.Count != 0)
        {
            filesWithFindings++;
            findingCount += findings.Count;
            foreach (var finding in findings.OrderBy(f => f.Position))
            {
                WriteFinding(path, finding);
            }
        }

        void Visit(IntermediateNode node, string? tagName = null)
        {
            switch (node)
            {
                case MarkupElementIntermediateNode element when element.TagName.ToLowerInvariant() is "script" or "style" or "template":
                    return;
                case MarkupElementIntermediateNode element:
                    foreach (var child in element.Children)
                    {
                        Visit(child, element.TagName);
                    }

                    return;
                case HtmlContentIntermediateNode content when content.Source is { } span:
                    AddFinding("text", span);
                    return;
                case HtmlAttributeIntermediateNode attribute:
                    if (displayAttributes.Contains(attribute.AttributeName) ||
                        (tagName is not null && componentDisplayAttributes.TryGetValue(tagName, out var names) && names.Contains(attribute.AttributeName)))
                    {
                        // In title="Open @name settings", the two literal chunks surround a C# expression.
                        SourceSpan? start = null;
                        var end = 0;
                        foreach (var child in attribute.Children)
                        {
                            if (child is HtmlAttributeValueIntermediateNode { Source: { } value })
                            {
                                start ??= value;
                                end = value.AbsoluteIndex + value.Length;
                            }
                            else
                            {
                                Flush();
                            }
                        }

                        Flush();

                        void Flush()
                        {
                            if (start is { } value)
                            {
                                AddFinding(attribute.AttributeName, value, end - value.AbsoluteIndex);
                                start = null;
                            }
                        }
                    }

                    return;
                default:
                    foreach (var child in node.Children)
                    {
                        Visit(child, tagName);
                    }

                    return;
            }
        }

        void AddFinding(string kind, SourceSpan span, int? length = null)
        {
            var raw = source.AsSpan(span.AbsoluteIndex, length ?? span.Length);
            var trimmed = raw.TrimStart();
            // Razor 6 treats the argument in `@rendermode RenderMode.InteractiveServer` as markup.
            // Skip the directive's line without losing visible text or shifting source locations.
            // https://learn.microsoft.com/aspnet/core/blazor/components/render-modes
            if (kind == "text" && raw is [' ' or '\t', ..]
                && source.AsSpan(span.AbsoluteIndex - span.CharacterIndex, span.CharacterIndex).TrimStart().SequenceEqual("@rendermode"))
            {
                var newline = raw.IndexOfAny('\r', '\n');
                trimmed = newline < 0 ? [] : raw[newline..].TrimStart();
            }

            var text = Regex.Replace(WebUtility.HtmlDecode(trimmed.ToString()), @"\s+", " ").Trim();
            if (!IsCandidate(text))
            {
                return;
            }

            var leading = raw.Length - trimmed.Length;
            var line = span.LineIndex + 1;
            var column = span.CharacterIndex + 1;
            for (var i = 0; i < leading; i++)
            {
                switch (raw[i])
                {
                    case '\r':
                        if (i + 1 < leading && raw[i + 1] == '\n')
                        {
                            i++;
                        }

                        goto case '\n';
                    case '\n':
                        line++;
                        column = 1;
                        break;
                    default:
                        column++;
                        break;
                }
            }

            findings.Add(new(span.AbsoluteIndex + leading, line, column, kind, text));
        }
    }

    if (filesWithParseErrors != 0)
    {
        Console.WriteLine($"Incomplete report: {findingCount} candidate(s) in {filesWithFindings} of {fileCount} successfully parsed Razor file(s); {filesWithParseErrors} skipped due to parse errors.");
        return 2;
    }

    if (fileCount == 0)
    {
        Console.Error.WriteLine("Dashboard hardcoded text report could not run: no Razor files found.");
        return 2;
    }

    Console.WriteLine($"{findingCount} candidate(s) in {filesWithFindings} of {fileCount} Razor file(s).");
    var libraryFindingCount = 0;
    foreach (var file in FindFiles(dashboard, "*.cs").Concat(FindDashboardScripts(dashboard)).Order(StringComparer.Ordinal))
    {
        var path = Path.GetRelativePath(Directory.GetCurrentDirectory(), file).Replace(Path.DirectorySeparatorChar, '/');
        var source = File.ReadAllText(file);
        var findings = file.EndsWith(".cs", StringComparison.Ordinal) ? FindFluentDefaults(source, path) : FindScriptText(source, path);
        foreach (var finding in findings.OrderBy(f => f.Position))
        {
            WriteFinding(path, finding);
            libraryFindingCount++;
        }
    }

    if (libraryFindingCount > 0)
    {
        Console.WriteLine($"{libraryFindingCount} candidate(s) from Dashboard libraries and JavaScript.");
    }

    if (baselinePath is not null)
    {
        Console.WriteLine($"{newFindings} not in the baseline.");
    }

    if (writeBaselinePath is not null)
    {
        WriteBaseline(writeBaselinePath, counts);
    }

    return failOnNew && newFindings > 0 ? 1 : 0;

    void WriteFinding(string path, Finding finding)
    {
        var key = new BaselineKey(path, finding.Kind, finding.Text);
        var count = counts[key] = counts.GetValueOrDefault(key) + 1;
        if (count > baseline.GetValueOrDefault(key))
        {
            newFindings++;
            var encoded = JsonEncodedText.Encode(finding.Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
            Console.WriteLine($"{path}:{finding.Line}:{finding.Column}: {finding.Kind}: \"{encoded}\"");
        }
    }
}

static Dictionary<BaselineKey, int> ReadBaseline(string path)
{
    var root = JsonNode.Parse(File.ReadAllText(path));
    if (root?["rule"]?.GetValue<string>() != Rule || root["entries"] is not JsonArray entries)
    {
        throw new InvalidDataException($"'{path}' is not a Dashboard hardcoded text baseline.");
    }

    var counts = new Dictionary<BaselineKey, int>();
    foreach (var entry in entries)
    {
        if (entry?["file"]?.GetValue<string>() is not { Length: > 0 } file ||
            entry["kind"]?.GetValue<string>() is not { Length: > 0 } kind ||
            entry["text"]?.GetValue<string>() is not { Length: > 0 } text ||
            entry["count"]?.GetValue<int>() is not > 0)
        {
            throw new InvalidDataException($"'{path}' contains an invalid entry: {entry}");
        }

        if (!counts.TryAdd(new(file, kind, text), entry["count"]!.GetValue<int>()))
        {
            throw new InvalidDataException($"'{path}' contains a duplicate entry for {file}: {kind}: {text}");
        }
    }

    return counts;
}

static void WriteBaseline(string path, Dictionary<BaselineKey, int> counts)
{
    var entries = new JsonArray();
    foreach (var (key, count) in counts.OrderBy(c => c.Key.File, StringComparer.Ordinal)
        .ThenBy(c => c.Key.Kind, StringComparer.Ordinal).ThenBy(c => c.Key.Text, StringComparer.Ordinal))
    {
        entries.Add((JsonNode)new JsonObject { ["file"] = key.File, ["kind"] = key.Kind, ["text"] = key.Text, ["count"] = count });
    }

    var root = new JsonObject { ["rule"] = Rule, ["entries"] = entries };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }) + "\n");
}

static IEnumerable<string> FindFiles(string directory, string pattern)
{
    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    foreach (var file in Directory.EnumerateFiles(directory, pattern, options))
    {
        yield return file;
    }

    foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
    {
        if (Path.GetFileName(child) is not ("bin" or "obj"))
        {
            foreach (var file in FindFiles(child, pattern))
            {
                yield return file;
            }
        }
    }
}

static IEnumerable<string> FindDashboardScripts(string dashboard)
{
    var scripts = Path.Combine(dashboard, "wwwroot", "js");
    // The top-level app scripts and colocated component modules are first-party.
    // Minified libraries and the terminal bundle are not.
    return FindFiles(dashboard, "*.razor.js")
        .Concat(Directory.Exists(scripts) ? Directory.EnumerateFiles(scripts, "app*.js") : []);
}

static IEnumerable<Finding> FindFluentDefaults(string source, string path)
{
    if (!source.Contains("ShowConfirmationAsync", StringComparison.Ordinal))
    {
        yield break;
    }

    var tree = CSharpSyntaxTree.ParseText(source, path: path);
    if (tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
    {
        throw new InvalidDataException(error.ToString());
    }

    string[] parameters = ["message", "title", "primaryButton", "secondaryButton"];
    string[] defaults = ["Confirmation", "Yes", "No"];
    var root = tree.GetRoot();
    foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax
            { Expression: IdentifierNameSyntax receiver, Name.Identifier.ValueText: "ShowConfirmationAsync" } ||
            !invocation.Ancestors().OfType<TypeDeclarationSyntax>().Any(type =>
                type.ParameterList?.Parameters.Any(p =>
                    p.Identifier.ValueText == receiver.Identifier.ValueText && IsFluentType(p.Type)) == true ||
                type.Members.OfType<FieldDeclarationSyntax>().Any(field =>
                    IsFluentType(field.Declaration.Type) && field.Declaration.Variables.Any(v =>
                        v.Identifier.ValueText == receiver.Identifier.ValueText))))
        {
            continue;
        }

        var arguments = invocation.ArgumentList.Arguments;
        var position = invocation.SpanStart;
        var location = tree.GetLineSpan(invocation.Span).StartLinePosition;
        for (var i = 1; i < parameters.Length; i++)
        {
            var argument = arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameters[i]);
            argument ??= i < arguments.Count && arguments[i].NameColon is null ? arguments[i] : null;
            var text = argument?.Expression switch
            {
                null or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } => defaults[i - 1],
                LiteralExpressionSyntax { Token.Value: string literal } => literal,
                _ => null
            };
            if (text is not null && IsCandidate(text))
            {
                yield return new(position, location.Line + 1, location.Character + 1, "Fluent confirmation " + parameters[i], text);
            }
        }
    }

    static bool IsFluentType(TypeSyntax? type) => type switch
    {
        IdentifierNameSyntax { Identifier.ValueText: "IDialogService" or "DialogService" } => true,
        QualifiedNameSyntax qualified => IsFluentType(qualified.Right),
        _ => false
    };
}

static IEnumerable<Finding> FindScriptText(string source, string path)
{
    // Preserve strings and source offsets while ignoring comments, e.g.
    // `label.innerText = labels.copyError || 'Copy failed'; // Not a finding`.
    const string literal = """(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')""";
    var tokens = Regex.Matches(source, $"""{literal}|`(?:\\.|[^`\\])*`|//[^\r\n]*|/\*[\s\S]*?\*/|[$\w]+|\|\||\?\?|[^\s]""")
        .Cast<Match>().Where(m => !m.Value.StartsWith("//", StringComparison.Ordinal) && !m.Value.StartsWith("/*", StringComparison.Ordinal)).ToArray();
    var positions = Microsoft.CodeAnalysis.Text.SourceText.From(source).Lines;
    var hasPlotlyLocale = tokens.Take(tokens.Length - 2)
        .Select((token, i) => (token.Value, Next: tokens[i + 1].Value, Last: tokens[i + 2].Value))
        .Any(t => t is ("Plotly", ".", "register")) &&
        tokens.Take(tokens.Length - 2)
        .Select((token, i) => (token.Value, Next: tokens[i + 1].Value, Last: tokens[i + 2].Value))
        .Any(t => t is ("moduleType", ":", "'locale'" or "\"locale\""));
    string? plotlyField = null;
    var localeEnd = -1;
    var fieldEnd = -1;
    var statementStart = 0;
    for (var i = 0; i < tokens.Length; i++)
    {
        var token = tokens[i];
        var value = token.Value;
        if (value is ";" or "{" or "}")
        {
            statementStart = i + 1;
        }

        if (hasPlotlyLocale && i + 3 < tokens.Length && value == "{" &&
            tokens[i + 1].Value == "moduleType" && tokens[i + 2].Value == ":" &&
            tokens[i + 3].Value is "'locale'" or "\"locale\"")
        {
            localeEnd = FindClose(i, "{", "}");
        }

        if (i == fieldEnd)
        {
            plotlyField = null;
        }

        if (i + 2 < localeEnd && tokens[i + 1].Value == ":" &&
            (value is "days" or "shortDays" or "months" or "shortMonths" && tokens[i + 2].Value == "[" ||
             value == "dictionary" && tokens[i + 2].Value == "{"))
        {
            plotlyField = value;
            i += 2;
            fieldEnd = FindClose(i, value == "dictionary" ? "{" : "[", value == "dictionary" ? "}" : "]");
            continue;
        }

        if (value[0] is not ('\'' or '"'))
        {
            continue;
        }

        var text = value[1..^1];
        if (!IsCandidate(text))
        {
            continue;
        }

        string? kind = plotlyField is not null &&
            (plotlyField == "dictionary" ? tokens[i - 1].Value == ":" : tokens[i - 1].Value is "[" or "," && tokens[i + 1].Value is "]" or ",")
            ? $"Plotly {plotlyField}" : null;
        if (kind is null && i >= 2 && tokens[i - 1].Value is "||" or "??")
        {
            var preceding = tokens.Skip(statementStart).Take(i - statementStart);
            if (preceding.Any(t => t.Value is "innerText" or "textContent" or "scrollToBottomLabel") ||
                (tokens[i - 2].Value == "name" && preceding.Any(t => t.Value == "traces")))
            {
                kind = "JavaScript display fallback";
            }
        }

        // The resource graph game draws this fallback on the canvas:
        // this.addText(message ?? (lives > 0 ? 'RESTARTING' : 'STOPPED'), x, y, color).
        if (kind is null && i > 0 && tokens[i - 1].Value is "?" or ":" &&
            tokens.Skip(statementStart).Take(i - statementStart).Any(t => t.Value == "addText") &&
            tokens.Skip(statementStart).Take(i - statementStart).Any(t => t.Value == "??"))
        {
            kind = "JavaScript display fallback";
        }

        if (kind is not null)
        {
            var line = positions.GetLinePosition(token.Index);
            yield return new(token.Index, line.Line + 1, line.Character + 1, kind, text);
        }
    }

    int FindClose(int start, string open, string close)
    {
        var depth = 1;
        for (var i = start + 1; i < tokens.Length; i++)
        {
            if (tokens[i].Value == open)
            {
                depth++;
            }
            else if (tokens[i].Value == close && --depth == 0)
            {
                return i;
            }
        }

        throw new InvalidDataException($"{path}:{positions.GetLinePosition(tokens[start].Index).Line + 1}: unterminated {open} in a Plotly locale.");
    }
}

static bool IsCandidate(string value)
{
    var isSingleToken = !value.Contains(' ');

    return value.Any(char.IsLetter)
        && value is not ("stdout" or "stderr" or "true" or "false")
        // Percentile and function-key notation, such as P50 and F6, is not English prose.
        && !Regex.IsMatch(value, @"\A(?:P(?:100|[0-9]{1,2})|F(?:[1-9]|1[0-9]|2[0-4]))\z")
        && !value.StartsWith("<!DOCTYPE ", StringComparison.OrdinalIgnoreCase)
        && !(isSingleToken && value.StartsWith('/'))
        && !(isSingleToken && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "tel");
}

file readonly record struct Finding(int Position, int Line, int Column, string Kind, string Text);
file readonly record struct BaselineKey(string File, string Kind, string Text);
