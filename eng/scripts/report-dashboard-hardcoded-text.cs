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
    foreach (var file in FindFiles(dashboard, "*.cs").Order(StringComparer.Ordinal))
    {
        var path = Path.GetRelativePath(Directory.GetCurrentDirectory(), file).Replace(Path.DirectorySeparatorChar, '/');
        var source = File.ReadAllText(file);
        foreach (var finding in FindFluentDefaults(source, path).OrderBy(f => f.Position))
        {
            WriteFinding(path, finding);
            libraryFindingCount++;
        }
    }

    if (libraryFindingCount > 0)
    {
        Console.WriteLine($"{libraryFindingCount} candidate(s) from Fluent confirmation dialogs.");
    }

    if (baselinePath is not null)
    {
        Console.WriteLine($"{newFindings} not in the baseline.");
    }

    if (failOnNew && newFindings > 0)
    {
        return 1;
    }

    if (writeBaselinePath is not null)
    {
        WriteBaseline(writeBaselinePath, counts);
    }

    return 0;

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
        var target = invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ShowConfirmationAsync" } member => member.Expression,
            MemberBindingExpressionSyntax { Name.Identifier.ValueText: "ShowConfirmationAsync" }
                when invocation.Parent is ConditionalAccessExpressionSyntax conditional => conditional.Expression,
            _ => null
        };
        var (receiver, memberOnly) = target switch
        {
            IdentifierNameSyntax id => (id.Identifier.ValueText, false),
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax id } => (id.Identifier.ValueText, true),
            _ => (null, false)
        };
        if (target is null || receiver is null || !IsFluentReceiver(invocation, receiver, memberOnly))
        {
            continue;
        }

        var arguments = invocation.ArgumentList.Arguments;
        var position = target.SpanStart;
        var location = tree.GetLineSpan(target.Span).StartLinePosition;
        for (var i = 0; i < parameters.Length; i++)
        {
            var argument = arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameters[i]);
            argument ??= i < arguments.Count && arguments[i].NameColon is null ? arguments[i] : null;
            var text = Unwrap(argument?.Expression) switch
            {
                null or DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.DefaultLiteralExpression }
                    when i > 0 => defaults[i - 1],
                LiteralExpressionSyntax { Token.Value: string literal } => literal,
                _ => null
            };
            if (text is not null && IsCandidate(text))
            {
                yield return new(position, location.Line + 1, location.Character + 1, "Fluent confirmation " + parameters[i], text);
            }
        }
    }

    static ExpressionSyntax? Unwrap(ExpressionSyntax? expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Unwrap(parenthesized.Expression),
        CastExpressionSyntax cast => Unwrap(cast.Expression),
        _ => expression
    };

    static bool IsFluentReceiver(InvocationExpressionSyntax invocation, string name, bool memberOnly)
    {
        foreach (var scope in invocation.Ancestors())
        {
            if (!memberOnly && scope is BlockSyntax block &&
                block.Statements.OfType<LocalDeclarationStatementSyntax>().FirstOrDefault(statement =>
                    statement.Declaration.Variables.Any(v => v.Identifier.ValueText == name)) is { } local)
            {
                return IsFluentType(local.Declaration.Type);
            }

            var parameters = scope switch
            {
                MethodDeclarationSyntax method => method.ParameterList,
                ConstructorDeclarationSyntax constructor => constructor.ParameterList,
                LocalFunctionStatementSyntax localFunction => localFunction.ParameterList,
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList,
                TypeDeclarationSyntax type => type.ParameterList,
                _ => null
            };
            if (!memberOnly && parameters?.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name) is { } parameter)
            {
                return IsFluentType(parameter.Type);
            }

            if (scope is TypeDeclarationSyntax declaringType)
            {
                return declaringType.Members.OfType<PropertyDeclarationSyntax>()
                    .Any(p => p.Identifier.ValueText == name && IsFluentType(p.Type)) ||
                    declaringType.Members.OfType<FieldDeclarationSyntax>().Any(field =>
                        IsFluentType(field.Declaration.Type) && field.Declaration.Variables.Any(v => v.Identifier.ValueText == name));
            }
        }

        return false;
    }

    static bool IsFluentType(TypeSyntax? type) => type switch
    {
        IdentifierNameSyntax { Identifier.ValueText: "IDialogService" or "DialogService" } => true,
        QualifiedNameSyntax qualified => IsFluentType(qualified.Right),
        NullableTypeSyntax nullable => IsFluentType(nullable.ElementType),
        _ => false
    };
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
