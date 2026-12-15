// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property ManagePackageVersionsCentrally=false
#:package Microsoft.AspNetCore.Razor.Language@6.0.36

using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Intermediate;

const string DashboardPath = "src/Aspire.Dashboard";

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage (from the repository root): dotnet run eng/scripts/report-dashboard-hardcoded-text.cs");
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
    return Report(dashboard);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Dashboard hardcoded text report could not run: {error.Message}");
    return 2;
}

static int Report(string dashboard)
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
    foreach (var file in FindRazorFiles(dashboard).Order(StringComparer.Ordinal))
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
                var encoded = JsonEncodedText.Encode(finding.Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
                Console.WriteLine($"{path}:{finding.Line}:{finding.Column}: {finding.Kind}: \"{encoded}\"");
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

    Console.WriteLine($"{findingCount} candidate(s) in {filesWithFindings} of {fileCount} Razor file(s).");
    return 0;
}

static IEnumerable<string> FindRazorFiles(string directory)
{
    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    foreach (var file in Directory.EnumerateFiles(directory, "*.razor", options))
    {
        yield return file;
    }

    foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
    {
        if (Path.GetFileName(child) is not ("bin" or "obj"))
        {
            foreach (var file in FindRazorFiles(child))
            {
                yield return file;
            }
        }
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
