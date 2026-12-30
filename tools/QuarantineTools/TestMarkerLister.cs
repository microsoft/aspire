// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// A quarantine, disable, skip or outerloop marker found on a test method or test type.
/// </summary>
/// <param name="Method">
/// Full name of the annotated member in the form the tool accepts as input:
/// <c>Namespace.Type.Method</c>, with nested types joined by <c>+</c>. For a type-level marker it is
/// the type's full name.
/// </param>
/// <param name="File">Path relative to the repository root, using <c>/</c> separators.</param>
/// <param name="Line">1-based line where the attribute starts.</param>
/// <param name="EndLine">1-based line where the attribute ends; later than <paramref name="Line"/> when it is wrapped.</param>
/// <param name="Kind">One of <see cref="TestMarkerLister.QuarantinedTestKind"/>, <see cref="TestMarkerLister.ActiveIssueKind"/>, <see cref="TestMarkerLister.SkipKind"/> or <see cref="TestMarkerLister.OuterloopTestKind"/>.</param>
/// <param name="Issue">The first http(s) URL in the attribute's reason argument, if any.</param>
/// <param name="Attribute">The attribute source text with Roslyn's normalized whitespace.</param>
/// <param name="Scope"><c>method</c> or <c>type</c>.</param>
/// <param name="Conditional">
/// True when the marker only applies under a condition: an <c>ActiveIssue</c> with arguments after the issue URL
/// (platforms, or a condition type and member), a <c>Skip</c> combined with <c>SkipUnless</c>/<c>SkipWhen</c>, or a
/// <c>Skip</c> whose value is a <c>?:</c> expression with an unresolved condition.
/// </param>
internal sealed record TestMarker(string Method, string File, int Line, int EndLine, string Kind, string? Issue, string Attribute, string Scope, bool Conditional);

/// <summary>A file that could not be read or parsed. Markers from such a file are not reported.</summary>
internal sealed record TestMarkerError(string File, string Message);

internal sealed record TestMarkerListResult(IReadOnlyList<TestMarker> Markers, IReadOnlyList<TestMarkerError> Errors);

/// <summary>
/// Lists test methods and types that carry a quarantine, disable, skip or outerloop marker.
/// </summary>
/// <remarks>
/// The output is deterministic so that automation can list two source trees and compare the sets:
/// records are sorted ordinally by file, member name, line and kind; paths use <c>/</c>; line endings in
/// attribute text are normalized to LF, even inside multiline literals.
/// </remarks>
internal static class TestMarkerLister
{
    public const string QuarantinedTestKind = "QuarantinedTest";
    public const string ActiveIssueKind = "ActiveIssue";
    public const string SkipKind = "Skip";
    public const string OuterloopTestKind = "OuterloopTest";

    // Exit code when at least one file could not be read or parsed. Results for the other files are still
    // printed. 1-3 are already used by the quarantine/unquarantine modes for usage, missing root and no match.
    public const int FileErrorExitCode = 4;

    // Preview so that new syntax in test files is not reported as a parse error before the repo's
    // configured language version catches up with the Roslyn package used here.
    private static readonly CSharpParseOptions s_parseOptions = new(LanguageVersion.Preview);

    // Matches the first http(s) URL in a reason string such as
    //   "Azure ServiceBus emulator is not reliable in CI - https://github.com/microsoft/aspire/issues/7066"
    // The URL ends at whitespace or a quote/bracket character that commonly wraps it.
    private static readonly Regex s_urlRegex = new(@"https?://[^\s""'<>()\[\]]+", RegexOptions.CultureInvariant);

    private static readonly (string Kind, Func<AttributeSyntax, bool> Matches)[] s_markerMatchers =
    [
        (QuarantinedTestKind, CreateMatcher("Aspire.TestUtilities.QuarantinedTest")),
        (ActiveIssueKind, CreateMatcher("Xunit.ActiveIssueAttribute")),
        (OuterloopTestKind, CreateMatcher("Aspire.TestUtilities.OuterloopTest")),
    ];

    /// <summary>
    /// Runs list mode: scans <paramref name="files"/> when given, otherwise every .cs file under the scan root,
    /// and writes the result to <paramref name="stdout"/>. File errors go to <paramref name="stderr"/> (and into
    /// the JSON <c>errors</c> array) and make the exit code <see cref="FileErrorExitCode"/>.
    /// </summary>
    public static int Run(string repoRoot, string? scanRootOverride, IReadOnlyList<string> files, bool json, TextWriter stdout, TextWriter stderr)
    {
        List<string> paths;
        if (files.Count > 0)
        {
            // Relative paths are resolved against the repository root, like --root, so automation can pass
            // repo-relative paths from `git diff --name-only` regardless of the working directory.
            paths = files.Select(f => Path.GetFullPath(Path.IsPathRooted(f) ? f : Path.Combine(repoRoot, f))).ToList();
        }
        else
        {
            var scanRoot = string.IsNullOrWhiteSpace(scanRootOverride)
                ? Path.Combine(repoRoot, "tests")
                : Path.GetFullPath(Path.IsPathRooted(scanRootOverride) ? scanRootOverride : Path.Combine(repoRoot, scanRootOverride));

            if (!Directory.Exists(scanRoot))
            {
                stderr.WriteLine($"Tests folder not found at: {scanRoot}");
                return 2;
            }

            paths = Program.EnumerateCsFiles(scanRoot).ToList();
        }

        var result = Scan(repoRoot, paths);

        if (json)
        {
            WriteJson(result, stdout);
        }
        else
        {
            WriteText(result, stdout);
        }

        foreach (var error in result.Errors)
        {
            stderr.WriteLine($"[error] {error.File}: {error.Message}");
        }

        return result.Errors.Count > 0 ? FileErrorExitCode : 0;
    }

    /// <summary>
    /// Scans the given files. Existing non-.cs files are ignored so that a list of changed files can be passed
    /// as is. Missing paths (of any extension), directories, and unreadable or unparseable .cs files are reported
    /// as errors, so a mistyped path or a test name passed by mistake fails instead of listing nothing.
    /// </summary>
    public static TestMarkerListResult Scan(string repoRoot, IEnumerable<string> files)
    {
        var perFile = files
            .Distinct(StringComparer.Ordinal)
            .AsParallel()
            .Select(f => ScanPath(f, ToDisplayPath(repoRoot, f)))
            .ToList();

        var markers = Sort(perFile.SelectMany(r => r.Markers));

        var errors = perFile
            .Where(r => r.Error is not null)
            .Select(r => r.Error!)
            .OrderBy(e => e.File, StringComparer.Ordinal)
            .ToList();

        return new TestMarkerListResult(markers, errors);
    }

    /// <summary>
    /// Lists the markers in one source text. Returns an error instead when the text has syntax errors,
    /// because a recovered tree can attach attributes to the wrong member.
    /// </summary>
    public static (IReadOnlyList<TestMarker> Markers, TestMarkerError? Error) ListMarkers(string text, string displayPath)
    {
        var tree = CSharpSyntaxTree.ParseText(text, s_parseOptions);
        var syntaxErrors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (syntaxErrors.Count > 0)
        {
            var first = syntaxErrors[0];
            var position = first.Location.GetLineSpan().StartLinePosition;
            var message = $"{syntaxErrors.Count} syntax error(s); first at ({position.Line + 1},{position.Character + 1}): {first.Id}: {first.GetMessage(CultureInfo.InvariantCulture)}";
            return ([], new TestMarkerError(displayPath, message));
        }

        var markers = new List<TestMarker>();
        foreach (var member in tree.GetCompilationUnitRoot().DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            var (scope, name) = member switch
            {
                MethodDeclarationSyntax method => ("method", GetFullName(method, method.Identifier.ValueText)),
                TypeDeclarationSyntax type => ("type", GetFullName(type, type.Identifier.ValueText)),
                _ => (null, null),
            };

            if (scope is null || name is null)
            {
                continue;
            }

            foreach (var attribute in member.AttributeLists.SelectMany(l => l.Attributes))
            {
                if (GetMarker(attribute) is not { } marker)
                {
                    continue;
                }

                var span = attribute.GetLocation().GetLineSpan();
                // Roslyn's canonical spacing, so a respaced or reflowed attribute reads the same:
                //   [ActiveIssue(\n    "https://...",\n    TestPlatforms.Windows)] -> ActiveIssue("https://...", TestPlatforms.Windows)
                var attributeText = attribute.NormalizeWhitespace(eol: "\n").ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
                markers.Add(new TestMarker(name, displayPath, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, marker.Kind, marker.Issue, attributeText, scope, marker.Conditional));
            }
        }

        return (markers, null);
    }

    public static void WriteText(TestMarkerListResult result, TextWriter writer)
    {
        // One tab-separated line per marker: kind ("?" suffix when conditional), scope, member name,
        // issue ("-" when none), file:line.
        foreach (var m in result.Markers)
        {
            var kind = m.Conditional ? m.Kind + "?" : m.Kind;
            writer.Write($"{kind}\t{m.Scope}\t{m.Method}\t{m.Issue ?? "-"}\t{m.File}:{m.Line}\n");
        }
    }

    public static void WriteJson(TestMarkerListResult result, TextWriter writer)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            // Fixed newline and relaxed escaping keep the output byte-identical across OSes and readable:
            // the default encoder would turn '+' in nested type names into \u002B.
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            json.WriteStartObject();
            json.WriteStartArray("markers");
            foreach (var m in result.Markers)
            {
                json.WriteStartObject();
                json.WriteString("method", m.Method);
                json.WriteString("file", m.File);
                json.WriteNumber("line", m.Line);
                json.WriteNumber("endLine", m.EndLine);
                json.WriteString("kind", m.Kind);
                json.WriteString("issue", m.Issue);
                json.WriteString("attribute", m.Attribute);
                json.WriteString("scope", m.Scope);
                json.WriteBoolean("conditional", m.Conditional);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("errors");
            foreach (var e in result.Errors)
            {
                json.WriteStartObject();
                json.WriteString("file", e.File);
                json.WriteString("message", e.Message);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }

        writer.Write(Encoding.UTF8.GetString(stream.ToArray()));
        writer.Write('\n');
    }

    /// <summary>
    /// Sorts ordinally by file, member name, line and kind. Line and kind break ties between overloads that share a
    /// name and between several markers on one attribute line, so the order never depends on scan order.
    /// </summary>
    internal static List<TestMarker> Sort(IEnumerable<TestMarker> markers) => markers
        .OrderBy(m => m.File, StringComparer.Ordinal)
        .ThenBy(m => m.Method, StringComparer.Ordinal)
        .ThenBy(m => m.Line)
        .ThenBy(m => m.Kind, StringComparer.Ordinal)
        .ToList();

    private static (IReadOnlyList<TestMarker> Markers, TestMarkerError? Error) ScanPath(string path, string displayPath)
    {
        if (Directory.Exists(path))
        {
            return ([], new TestMarkerError(displayPath, "Path is a directory; --files takes files. Use -r/--root to scan a folder."));
        }

        if (!File.Exists(path))
        {
            return ([], new TestMarkerError(displayPath, "File not found."));
        }

        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return ([], null);
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], new TestMarkerError(displayPath, $"Failed to read file: {ex.Message}"));
        }

        return ListMarkers(text, displayPath);
    }

    private static (string Kind, string? Issue, bool Conditional)? GetMarker(AttributeSyntax attribute)
    {
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        var positional = arguments.Where(a => a.NameEquals is null).ToList();

        foreach (var (kind, matches) in s_markerMatchers)
        {
            if (matches(attribute))
            {
                // The reason is the first positional argument. ActiveIssue takes further positional arguments
                // that restrict it to some platforms or to a condition, for example:
                //   [ActiveIssue("https://...")]                                       always disabled
                //   [ActiveIssue("https://...", TestPlatforms.Windows)]                disabled on Windows only
                //   [ActiveIssue("https://...", typeof(PlatformDetection), nameof(PlatformDetection.IsRunningOnCI))]
                var conditional = kind == ActiveIssueKind && positional.Count > 1;
                return (kind, FindUrl(positional.FirstOrDefault()?.Expression), conditional);
            }
        }

        // xUnit's Skip named argument on [Fact], [Theory], derived test attributes and data rows such as
        // [InlineData(false, Skip = "https://...")]. With SkipUnless/SkipWhen the skip only applies when the
        // named member says so, e.g. [Fact(Skip = "Requires Windows.", SkipUnless = nameof(IsWindows))].
        var skip = arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "Skip");
        if (skip is null)
        {
            return null;
        }

        var skipValue = GetEffectiveSkipExpression(skip.Expression);
        if (skipValue.Kind() is SyntaxKind.NullLiteralExpression or SyntaxKind.DefaultLiteralExpression or SyntaxKind.DefaultExpression)
        {
            // xUnit skips whenever the reason is non-null, including [Fact(Skip = "")].
            return null;
        }

        // A conditional value such as Skip = OperatingSystem.IsWindows() ? "Not on Windows" : null skips only
        // when the condition picks the non-null branch.
        if (skipValue is ConditionalExpressionSyntax conditionalSkip)
        {
            return (SkipKind, FindUrl(conditionalSkip.WhenTrue) ?? FindUrl(conditionalSkip.WhenFalse), true);
        }

        var skipConditional = arguments.Any(a => a.NameEquals?.Name.Identifier.ValueText is "SkipUnless" or "SkipWhen");
        return (SkipKind, FindUrl(skipValue), skipConditional);
    }

    // Listing is syntax-only: fold literal branches without trying to resolve named constants.
    private static ExpressionSyntax GetEffectiveSkipExpression(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => GetEffectiveSkipExpression(parenthesized.Expression),
        ConditionalExpressionSyntax conditional => GetEffectiveSkipExpression(conditional.Condition).Kind() switch
        {
            SyntaxKind.TrueLiteralExpression => GetEffectiveSkipExpression(conditional.WhenTrue),
            SyntaxKind.FalseLiteralExpression => GetEffectiveSkipExpression(conditional.WhenFalse),
            _ => conditional,
        },
        _ => expression,
    };

    private static string? FindUrl(ExpressionSyntax? expression)
    {
        // Only string literals are inspected; a reason held in a constant is reported without an issue.
        if (expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            return null;
        }

        var match = s_urlRegex.Match(literal.Token.ValueText);
        return match.Success ? match.Value.TrimEnd('.', ',', ';', ':') : null;
    }

    private static string GetFullName(SyntaxNode member, string identifier)
    {
        var (ns, typeChain) = Program.GetEnclosingNames(member);
        var builder = new StringBuilder();
        if (!string.IsNullOrEmpty(ns))
        {
            builder.Append(ns).Append('.');
        }

        // Nested types are joined with '+', the same form -q/-u accept, so a listed name can be passed back.
        if (member is TypeDeclarationSyntax)
        {
            typeChain.Add(identifier);
            builder.Append(string.Join('+', typeChain));
        }
        else
        {
            builder.Append(string.Join('+', typeChain)).Append('.').Append(identifier);
        }

        return builder.ToString();
    }

    private static Func<AttributeSyntax, bool> CreateMatcher(string attributeFullName)
    {
        Program.PrepareAttributeHandling(attributeFullName, out _, out _, out var matcher);
        return matcher;
    }

    private static string ToDisplayPath(string repoRoot, string path) => Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
}
