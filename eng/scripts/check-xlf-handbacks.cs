// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Checks translated XLF strings returned by OneLoc against their English source.
//
//   dotnet run eng/scripts/check-xlf-handbacks.cs -- --base <commit> [--head <commit>] [--report-hand-edits]
//
// Only new or changed source/target pairs are checked, so existing translation debt is reported
// when its pair next changes. Without --head, the working tree is checked, including untracked
// catalogs. Each finding is one stderr line: <path>:<trans-unit id> [<language>]: <problem>.
//
// --report-hand-edits also reports edited or removed translations whose English source didn't
// change, except for UpdateXlf's reset to English with state="new". Outside a OneLoc handback,
// or a backport that copies one, a hand edit is overwritten by the next handback.
//
// Exit codes: 0 when every checked pair is valid, 1 when any finding is reported, and 2 when the
// check can't run. PR CI reports findings without failing because the fix belongs in the English
// source strings, not in the OneLoc handback.

#:package Markdig
#:package Spectre.Console

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Markdig;
using Markdig.Extensions.AutoLinks;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Spectre.Console;

string? baseArgument = null;
string? headArgument = null;
var reportHandEdits = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--base" when i + 1 < args.Length:
            baseArgument = args[++i];
            break;
        case "--head" when i + 1 < args.Length:
            headArgument = args[++i];
            break;
        case "--report-hand-edits":
            reportHandEdits = true;
            break;
        default:
            Console.Error.WriteLine($"Unexpected argument: {args[i]}");
            return 2;
    }
}

if (baseArgument is null)
{
    Console.Error.WriteLine("Usage: dotnet run eng/scripts/check-xlf-handbacks.cs -- --base <commit> [--head <commit>] [--report-hand-edits]");
    return 2;
}

try
{
    var workspace = Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel").TrimEnd('\r', '\n');
    var baseCommit = Git(workspace, "rev-parse", "--verify", "--end-of-options", $"{baseArgument}^{{commit}}").Trim();
    var headCommit = headArgument is null ? null : Git(workspace, "rev-parse", "--verify", "--end-of-options", $"{headArgument}^{{commit}}").Trim();
    string[] revisions = headCommit is null ? [baseCommit] : [baseCommit, headCommit];
    string[] scope = [":(glob)src/**/*.xlf", ":(glob)extension/loc/xlf/*.xlf"];
    // Include deletions: removing a whole catalog drops every translation in it, which
    // --report-hand-edits must report like a removed unit when the English didn't change.
    var changes = Fields(Git(workspace, ["diff", "--name-status", "-z", "--find-renames", "--diff-filter=AMRD", .. revisions, "--", .. scope]));
    var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
    var deleted = new HashSet<string>(StringComparer.Ordinal);
    // Git -z fields: M\0path\0, A\0path\0, D\0path\0, or R100\0old-path\0new-path\0.
    for (var i = 0; i < changes.Length;)
    {
        var status = changes[i++];
        var path = changes[i++];
        if (status.StartsWith('R'))
        {
            paths[changes[i++]] = path;
        }
        else if (status == "D")
        {
            if (reportHandEdits)
            {
                paths[path] = path;
                deleted.Add(path);
            }
        }
        else
        {
            paths[path] = status == "A" ? null : path;
        }
    }

    if (headCommit is null)
    {
        var basePaths = Fields(Git(workspace, ["ls-tree", "-rz", "--name-only", baseCommit])).ToHashSet(StringComparer.Ordinal);
        foreach (var path in Fields(Git(workspace, ["ls-files", "-z", "--others", "--exclude-standard", "--", .. scope])))
        {
            deleted.Remove(path);
            paths.TryAdd(path, basePaths.Contains(path) ? path : null);
        }
    }

    // The VS Code import (`yarn run localize`) restores manifest link destinations from English, so
    // a translated destination never reaches users. Only skip those destinations when the checked
    // revision has that repair; it's extension/gulpfile.js's restoreLinkTargets.
    const string gulpfile = "extension/gulpfile.js";
    var gulp = headCommit is null
        ? (File.Exists(Path.Combine(workspace, gulpfile)) ? File.ReadAllText(Path.Combine(workspace, gulpfile)) : "")
        : Git(workspace, "ls-tree", "--name-only", headCommit, "--", gulpfile).Length == 0 ? "" : Encoding.UTF8.GetString(GitBytes(workspace, "show", $"{headCommit}:{gulpfile}"));
    var importRepairsLinks = gulp.Contains("restoreLinkTargets", StringComparison.Ordinal);
    var plainText = PlainTextResources(workspace, headCommit);
    var englishDocuments = new Dictionary<string, XDocument?>(StringComparer.Ordinal);

    var findings = 0;
    var errors = 0;
    var checkedEntries = 0;
    foreach (var (path, oldPath) in paths.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        Dictionary<string, Entry> current;
        Dictionary<string, Entry> previous;
        try
        {
            current = deleted.Contains(path)
                ? []
                : Read(path, headCommit is null ? File.ReadAllBytes(Path.Combine(workspace, path)) : GitBytes(workspace, "show", $"{headCommit}:{path}"), importRepairsLinks, plainText);
            previous = oldPath is null ? [] : Read(oldPath, GitBytes(workspace, "show", $"{baseCommit}:{oldPath}"), importRepairsLinks, plainText);
            if (oldPath is not null && oldPath != path)
            {
                previous = Renamed(previous, current);
            }

            if (reportHandEdits)
            {
                foreach (var (key, old) in previous)
                {
                    if (old.Target is not null && (current.TryGetValue(key, out var entry)
                        ? entry.Target is null && old.Source == entry.Source
                        : EnglishSourceUnchanged(path, key[..key.IndexOf('\0')], old, workspace, headCommit, englishDocuments)))
                    {
                        Console.Error.WriteLine($"{path}:{old.Id} [{old.Language}]: translation was removed but its English source didn't change. {HandEditAdvice(path)}");
                        findings++;
                    }
                }
            }
        }
        catch (CheckException error)
        {
            // Keep checking other catalogs: one malformed handback shouldn't hide findings in the rest.
            Console.Error.WriteLine($"XLF handback check could not run: {error.Message}");
            errors++;
            continue;
        }

        foreach (var (key, entry) in current)
        {
            previous.TryGetValue(key, out var old);
            // A note change makes UpdateXlf mark the unit needs-review-translation, and OneLoc can
            // return it as state="translated" with the same text. Check it again then, so a string
            // sent back for review still reports if its translation is still broken.
            var unchanged = old is not null && old with { State = entry.State } == entry;
            var reviewed = unchanged && old!.State != entry.State && entry.State is not (null or "new") && !entry.State.StartsWith("needs-", StringComparison.Ordinal);
            if (entry.Target is null || (unchanged && !reviewed))
            {
                continue;
            }

            checkedEntries++;
            // UpdateXlf also resets a target to the English text (state="new") without a source
            // change, for example when the translation's placeholders no longer match. That's
            // generated, unlike an English replacement still marked as translated.
            var generatedReset = entry.State == "new" && entry.Target == entry.Source;
            if (reportHandEdits && old is not null && old.Source == entry.Source && old.Target != entry.Target && !generatedReset)
            {
                Console.Error.WriteLine($"{path}:{entry.Id} [{entry.Language}]: translation changed but its English source didn't. {HandEditAdvice(path)}");
                findings++;
            }

            foreach (var problem in Validate(path, entry))
            {
                Console.Error.WriteLine($"{path}:{entry.Id} [{entry.Language}]: {problem}");
                findings++;
            }
        }
    }

    Console.WriteLine($"Checked {checkedEntries} changed XLF source/target pairs in {paths.Count - deleted.Count} files.");
    return errors > 0 ? 2 : findings > 0 ? 1 : 0;
}
catch (Exception error) when (error is CheckException or XmlException or IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine($"XLF handback check could not run: {error.Message}");
    return 2;
}

// Renaming a RESX file renames its XLF catalogs and changes <file original>, for example
// "../InitStrings.resx" to "../InitCommandStrings.resx". Pair a single-section catalog with its
// renamed section so its units still compare against their previous translations.
// In the VS Code catalogs `yarn run localize` copies note changes without marking existing
// translations for review, so only a new key gets a string retranslated there.
static string HandEditAdvice(string path) =>
    "Unless this copies a OneLoc handback (for example, a backport), OneLoc will overwrite it. " +
    (path.StartsWith("extension/", StringComparison.Ordinal)
        ? "To get it retranslated, give the string a new key with the same English."
        : "To get it retranslated, change the translator note, or give the string a new key with the same English.");

static Dictionary<string, Entry> Renamed(Dictionary<string, Entry> previous, Dictionary<string, Entry> current)
{
    var oldOriginals = previous.Keys.Select(key => key[..key.IndexOf('\0')]).Distinct(StringComparer.Ordinal).ToArray();
    var newOriginals = current.Keys.Select(key => key[..key.IndexOf('\0')]).Distinct(StringComparer.Ordinal).ToArray();
    if (oldOriginals.Length != 1 || newOriginals.Length != 1 || oldOriginals[0] == newOriginals[0])
    {
        return previous;
    }

    return previous.ToDictionary(pair => newOriginals[0] + pair.Key[oldOriginals[0].Length..], pair => pair.Value, StringComparer.Ordinal);
}

static bool EnglishSourceUnchanged(string path, string original, Entry old, string workspace, string? headCommit, Dictionary<string, XDocument?> documents)
{
    // VS Code's committed English export has package and bundle sections. For RESX, XLIFF's
    // original is relative to its xlf directory, e.g. original="../Dialogs.resx".
    var isExtension = path.StartsWith("extension/", StringComparison.Ordinal);
    string englishPath;
    if (isExtension)
    {
        englishPath = "extension/loc/aspire-vscode.xliff";
    }
    else
    {
        var xlfDirectory = path.LastIndexOf("/xlf/", StringComparison.Ordinal);
        if (xlfDirectory < 0 || !original.StartsWith("../", StringComparison.Ordinal) ||
            !original.EndsWith(".resx", StringComparison.Ordinal) || original.AsSpan(3).IndexOfAny('/', '\\', ':') >= 0)
        {
            return false;
        }

        englishPath = $"{path[..xlfDirectory]}/{original[3..]}";
    }

    if (!documents.TryGetValue(englishPath, out var document))
    {
        var localPath = Path.Combine(workspace, englishPath);
        var bytes = headCommit is null
            ? (File.Exists(localPath) ? File.ReadAllBytes(localPath) : null)
            : Git(workspace, "ls-tree", "--name-only", headCommit, "--", englishPath).Length != 0
                ? GitBytes(workspace, "show", $"{headCommit}:{englishPath}")
                : null;
        document = bytes is null ? null : ReadXml(englishPath, bytes);
        documents.Add(englishPath, document);
    }

    if (document is null)
    {
        return false;
    }

    if (isExtension)
    {
        XNamespace ns = "urn:oasis:names:tc:xliff:document:1.2";
        return document.Root?.Elements(ns + "file").Where(file => (string?)file.Attribute("original") == original)
            .SelectMany(file => file.Descendants(ns + "trans-unit"))
            .Any(unit => (string?)unit.Attribute("id") == old.Id && (string?)unit.Element(ns + "source") == old.Source) == true;
    }

    return document.Root?.Elements("data").Any(data => (string?)data.Attribute("name") == old.Id && (string?)data.Element("value") == old.Source) == true;
}

static XDocument ReadXml(string path, byte[] xml)
{
    try
    {
        // Parse bytes so the XML declaration and BOM determine the encoding.
        using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }
    catch (Exception error) when (error is XmlException or ArgumentException or NotSupportedException)
    {
        throw new CheckException($"{path}: {error.Message}");
    }
}

static Dictionary<string, Entry> Read(string path, byte[] xml, bool importRepairsLinks, HashSet<string> plainText)
{
    var document = ReadXml(path, xml);
    XNamespace ns = "urn:oasis:names:tc:xliff:document:1.2";
    if (document.Root?.Name != ns + "xliff" || (string?)document.Root.Attribute("version") != "1.2")
    {
        throw new CheckException($"{path}: expected an XLIFF 1.2 document");
    }

    var files = document.Root.Elements(ns + "file").ToArray();
    if (files.Length == 0)
    {
        throw new CheckException($"{path}: expected at least one <file>");
    }

    var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
    foreach (var file in files)
    {
        var language = (string?)file.Attribute("target-language");
        var original = (string?)file.Attribute("original");
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(original))
        {
            throw new CheckException($"{path}: each <file> requires original and target-language attributes");
        }

        var bodies = file.Elements(ns + "body").ToArray();
        if (bodies.Length != 1)
        {
            throw new CheckException($"{path}: each <file> requires exactly one <body>");
        }

        foreach (var unit in bodies[0].Descendants(ns + "trans-unit"))
        {
            var id = (string?)unit.Attribute("id");
            var sources = unit.Elements(ns + "source").ToArray();
            var targets = unit.Elements(ns + "target").ToArray();
            if (string.IsNullOrWhiteSpace(id) || sources.Length != 1 || targets.Length > 1)
            {
                throw new CheckException($"{path}:{id} [{language}]: expected id, one source, and at most one target");
            }

            // Untranslated units can omit <target>. Keep them, without validating, so a translation
            // added later is still compared with this English source for --report-hand-edits.
            var source = sources[0];
            var target = targets.Length == 0 ? null : targets[0];
            // Include the original and language: XLIFF can contain multiple <file> elements
            // that reuse message IDs. Translation state and notes are deliberately not identity.
            var key = $"{original}\0{language}\0{id}";
            var vsCodeManifest = path.StartsWith("extension/", StringComparison.Ordinal) && original == "package";
            var entry = new Entry(id, language, source.Value, target?.Value, InlineTags(source), target is null ? "" : InlineTags(target),
                (string?)target?.Attribute("state"),
                RendersMarkup: path.StartsWith("src/Aspire.Cli/", StringComparison.Ordinal) && !plainText.Contains($"{Path.GetFileName(path).Split('.')[0]}.{id}"),
                VsCodeManifest: vsCodeManifest,
                RepairsLinkTargets: importRepairsLinks && vsCodeManifest);
            if (!entries.TryAdd(key, entry))
            {
                throw new CheckException($"{path}:{id} [{language}]: duplicate trans-unit");
            }
        }
    }

    return entries;
}

static string InlineTags(XElement element) =>
    string.Join("\n", element.Elements().Select(child =>
        $"{child.Name} {string.Join(" ", child.Attributes().Where(a => !a.IsNamespaceDeclaration).OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => $"{a.Name}={a.Value}"))} [{(Tokens.NativeCode.Contains(child.Name.LocalName) ? child.Value : InlineTags(child))}]").Order(StringComparer.Ordinal));

static IEnumerable<string> Validate(string path, Entry entry)
{
    // Units without a <target> are never validated; Read keeps them only for --report-hand-edits.
    var translation = entry.Target ?? throw new InvalidOperationException($"{entry.Id} has no target.");

    // An explicit <target/> isn't "untranslated" in either pipeline: @vscode/l10n-dev rejects it
    // (extension/scripts/sync-locale-xlf.cjs omits the element instead), and a .NET handback that
    // blanks a string is never an intended translation.
    if (translation.Trim().Length == 0 && entry.Source.Trim().Length > 0)
    {
        yield return path.StartsWith("extension/", StringComparison.Ordinal)
            ? "translation is empty; `yarn run localize` rejects an empty <target>, so remove the element to leave the string untranslated."
            : "translation is empty; remove the <target> to leave the string untranslated.";
        yield break;
    }

    // Validate what VS Code shows: the import restores manifest link destinations from English, or
    // drops the translation (users see English) when it can't. Keep checking the other tokens of a
    // dropped translation, since the next handback will have the same problems.
    var linksDropped = false;
    if (entry.RepairsLinkTargets)
    {
        if (VsCodeImport.RestoreLinkTargets(entry.Source, translation) is { } restored)
        {
            translation = restored;
        }
        else
        {
            linksDropped = true;
            yield return "links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.";
        }
    }

    if (entry.SourceInline != entry.TargetInline)
    {
        yield return "inline XLIFF markup differs from source.";
    }

    // Tokens that the runtime parses must match exactly as a multiset. Order can change
    // because translations legitimately reorder placeholders and markup.
    foreach (var (kind, pattern) in Tokens.Exact)
    {
        var source = Matches(pattern, entry.Source);
        var target = Matches(pattern, translation);
        if (!source.SequenceEqual(target, StringComparer.Ordinal))
        {
            yield return $"{kind} differ from source; expected {Describe(source)}, found {Describe(target)}.";
        }
    }

    if (HtmlBalanced(entry.Source) && !HtmlBalanced(translation))
    {
        yield return "markup tags are incorrectly nested.";
    }

    // A stray brace makes string.Format throw even when every placeholder survives, for example
    // "Hola {0} }". Only check strings whose source is itself a valid format string.
    if (Matches(Tokens.Exact[0].Pattern, entry.Source).Length > 0 && ValidFormat(entry.Source) && !ValidFormat(translation))
    {
        yield return "format string has an invalid format item or an unmatched brace.";
    }

    var sourceLinks = LinkTargets(entry.Source).Order(StringComparer.Ordinal).ToArray();
    var targetLinks = LinkTargets(translation).Order(StringComparer.Ordinal).ToArray();
    if (!linksDropped && !sourceLinks.SequenceEqual(targetLinks, StringComparer.Ordinal))
    {
        yield return $"link targets differ from source; expected {Describe(sourceLinks)}, found {Describe(targetLinks)}.";
    }
    else if (!linksDropped && entry.VsCodeManifest)
    {
        // VS Code parses manifest links one line at a time. A physical newline in a translated
        // label leaves the Markdown destination intact, but the UI shows it as plain text.
        var sourceRenderedLinks = VsCodeImport.RenderedLinkTargets(entry.Source);
        var targetRenderedLinks = VsCodeImport.RenderedLinkTargets(translation);
        if (!sourceRenderedLinks.SequenceEqual(targetRenderedLinks, StringComparer.Ordinal))
        {
            yield return $"link targets rendered by VS Code differ from source; expected {Describe(sourceRenderedLinks)}, found {Describe(targetRenderedLinks)}.";
        }
    }

    // [](url) renders as a link with nothing to click.
    if (!linksDropped && EmptyLinkLabels(translation) > EmptyLinkLabels(entry.Source))
    {
        yield return "a link has no text.";
    }

    // AIAgentsHelp.razor.cs substitutes whole Markdown links for {3} and {4} and a CLI command in
    // a bash block in both descriptions. A translation can keep those placeholders but hide a link
    // inside code, e.g. ``{3}``, or move the command out of its block.
    if (path.StartsWith("src/Aspire.Dashboard/Resources/xlf/Dialogs.", StringComparison.Ordinal) &&
        entry.Id is "AIAgentsDialogAppHostDescription" or "AIAgentsDialogStandaloneDescription" &&
        ValidFormat(translation) &&
        FormattedHelpLinks(entry.Source, entry.Id) is { } sourceHelpLinks)
    {
        if (FormattedHelpLinks(translation, entry.Id) is not { } targetHelpLinks)
        {
            yield return "format string can't be formatted with the dashboard's arguments.";
        }
        else if (!sourceHelpLinks.SequenceEqual(targetHelpLinks, StringComparer.Ordinal))
        {
            yield return $"formatted Markdown differs from source; expected {Describe(sourceHelpLinks)}, found {Describe(targetHelpLinks)}.";
        }
    }

    // Losing a ``` fence turns the rest of a Markdown message into code, or code into prose,
    // even when every token inside survives.
    var sourceBlocks = CodeBlocks(entry.Source);
    var targetBlocks = CodeBlocks(translation);
    if (targetBlocks.Count != sourceBlocks.Count)
    {
        yield return $"code blocks differ from source; expected {sourceBlocks.Count}, found {targetBlocks.Count}.";
    }
    else if (targetBlocks.Open && !sourceBlocks.Open)
    {
        yield return "a code fence isn't closed.";
    }

    var sourceTags = SpectreTags(entry.Source);
    var targetTags = SpectreTags(translation);
    if (!sourceTags.Order(StringComparer.Ordinal).SequenceEqual(targetTags.Order(StringComparer.Ordinal), StringComparer.Ordinal))
    {
        yield return $"Spectre tags differ from source; expected {Describe(sourceTags)}, found {Describe(targetTags)}.";
    }
    else if (Balanced(sourceTags) && !Balanced(targetTags))
    {
        yield return "Spectre tags are incorrectly nested.";
    }
    // When the source is Spectre markup, every unescaped bracket in the target is parsed as a
    // style, so an extra invalid tag such as [yellow][amarillo]Texto[/] still crashes the CLI.
    else if ((sourceTags.Count > 0 || entry.RendersMarkup || entry.Source.Contains("[[") || entry.Source.Contains("]]")) &&
             ParsesAsMarkup(entry.Source) && !ParsesAsMarkup(translation))
    {
        yield return "Spectre markup is invalid; the CLI throws if it renders this string as markup.";
    }

    // Literal text users copy (commands, flags, URLs, code) must survive verbatim, but the
    // translation may change the surrounding quotes or attach particles. For example, Korean
    // writes "https://aka.ms/aspire)에" and German writes „aspire setup --force“; both keep
    // the literal intact, so only check that each source occurrence still appears in the target.
    // Link destinations were compared above, so drop them from both sides: a changed link isn't
    // reported twice, and a link's URL doesn't satisfy a plain-text copy of it elsewhere.
    // Count URL matches only from the beginning of each URL, so an address embedded in another
    // address's query, such as https://other.test/?url=https://aspire.dev, isn't standalone.
    var sourceText = WithoutLinkTargets(entry.Source);
    var targetText = WithoutLinkTargets(translation);
    foreach (var (kind, pattern, lead, trail) in Tokens.Verbatim)
    {
        var sourceTokens = Matches(pattern, sourceText);
        if (sourceTokens.Length == 0)
        {
            continue;
        }

        var checksDelimitedText = kind is "code spans" or "commands";
        var codeSpans = checksDelimitedText ? Matches(Tokens.CodeSpans, targetText) : [];
        var outsideCode = checksDelimitedText ? Tokens.CodeSpans.Replace(targetText, " ") : targetText;
        var delimitedText = checksDelimitedText ? Matches(Tokens.CommandDelimiters, targetText) : [];
        var prose = checksDelimitedText ? Tokens.CommandDelimiters.Replace(targetText, " ") : targetText;
        var targetFlags = kind == "flags" ? Matches(pattern, targetText).ToLookup(token => token, StringComparer.Ordinal) : null;
        var missing = sourceTokens
            .Where(token => token.Trim().Length > 0)
            .GroupBy(token => token, StringComparer.Ordinal)
            .Where(group => CountTargetMatches(group.Key) < group.Count())
            .Select(group => group.Key)
            .ToArray();
        if (missing.Length > 0)
        {
            yield return $"{kind} missing from target: {Describe(missing)}.";
        }

        int CountTargetMatches(string token)
        {
            if (targetFlags is not null)
            {
                // A particle or full-width punctuation can attach to an inline value, as in
                // "--log-file=PATH를" or "--mcp=false，". The value pattern consumes it, so accept a
                // non-ASCII continuation like the URL check does; "--log-file=PATHS" still differs.
                return targetFlags[token].Count()
                    + targetFlags.Where(group => group.Key.Length > token.Length && group.Key.StartsWith(token, StringComparison.Ordinal)
                        && token.IndexOfAny(['=', ':']) > 0 && !char.IsAscii(group.Key[token.Length]))
                        .Sum(group => group.Count());
            }

            var escaped = Regex.Escape(token);
            if (kind == "URLs")
            {
                return pattern.Matches(targetText).Count(match => Regex.IsMatch(match.Value, $@"\A{escaped}{trail}"));
            }

            // Delimiters can change, but a command inside them must match in full:
            // 'aspire init example' cannot satisfy a source `aspire init`. Without delimiters,
            // nothing separates arguments from prose, so "Ejecuta aspire init example --flag"
            // can't satisfy it either: an undelimited command must end the text or a clause.
            var isCommand = checksDelimitedText && Tokens.CommandStart.IsMatch(token);
            return isCommand
                ? delimitedText.Count(command => command.Trim() == token.Trim()) + Regex.Count(prose, $"{lead}{escaped}{trail}{Tokens.UndelimitedCommandEnd}")
                : codeSpans.Count(span => span == token) + Regex.Count(outsideCode, $"{lead}{escaped}{trail}");
        }
    }
}

static string[] Matches(Regex pattern, string text) =>
    pattern.Matches(text).Where(match => match.Groups["token"].Success)
        .Select(match => match.Groups["url"].Success ? TrimUrl(match.Groups["token"].Value) :
            match.Groups["flag"].Success ? TrimSentencePunctuation(match.Groups["token"].Value) : match.Groups["token"].Value.Trim())
        .Order(StringComparer.Ordinal).ToArray();

static string TrimSentencePunctuation(string text) => text.TrimEnd('.', ',', ';', '!', '?', '。', '，', '；', '！', '？');

static string TrimUrl(string url)
{
    // Sentence punctuation is not part of a URL; retain balanced parentheses in paths,
    // e.g. https://example.test/a_(b), but remove the Markdown destination's closing ')'.
    url = TrimSentencePunctuation(url);
    while (url.EndsWith(')') && url.Count(c => c == ')') > url.Count(c => c == '('))
    {
        url = url[..^1];
    }

    return url;
}

static string[]? FormattedHelpLinks(string format, string id)
{
    const string Link3 = "https://example.invalid/markdown-argument-3";
    const string Link4 = "https://example.invalid/markdown-argument-4";
    var standalone = id == "AIAgentsDialogStandaloneDescription";
    object[] args =
    [
        standalone ? "aspire otel logs --dashboard-url https://example.invalid" : "https://example.invalid/learn",
        standalone ? "https://example.invalid/learn" : "https://example.invalid/install",
        standalone ? "https://example.invalid/install" : "aspire agent init",
        $"[`aspire logs`]({Link3})",
        $"[`aspire export`]({Link4})"
    ];
    string markdown;
    try
    {
        markdown = string.Format(CultureInfo.InvariantCulture, format, args);
    }
    catch (FormatException)
    {
        return null;
    }

    var command = standalone ? (string)args[0] : (string)args[2];
    var document = Markdown.Parse(markdown, Tokens.DashboardHelpPipeline);
    // The dashboard's copy button copies the fenced block, so the command placeholder must stay
    // alone in it: "Ejecute {2}:\n```bash\nlisto\n```" keeps every token but copies prose.
    // Only ASCII whitespace is trimmed; a pasted NBSP or U+3000 makes the shell reject the command.
    var fencedCommand = document.Descendants<FencedCodeBlock>()
        .Any(block => block.Lines.ToString().Trim(' ', '\t', '\r', '\n') == command)
        ? [standalone ? "```{0}```" : "```{2}```"]
        : Array.Empty<string>();
    return document.Descendants<LinkInline>()
        .Where(link => !link.IsImage && link.Url is Link3 or Link4)
        .Select(link => link.Url == Link3 ? "{3}" : "{4}")
        .Concat(fencedCommand).Order(StringComparer.Ordinal).ToArray();
}

// Keep each finding on one line so CI can turn it into one annotation.
static string Describe(IEnumerable<string> tokens) => $"[{string.Join(", ", tokens.Select(token => $"'{token.ReplaceLineEndings("\\n")}'"))}]";

static bool HtmlBalanced(string text)
{
    var stack = new Stack<string>();
    foreach (Match match in Tokens.Exact[1].Pattern.Matches(text))
    {
        var tag = match.Groups["token"].Value;
        var name = Regex.Match(tag, @"^</?([A-Za-z]+)").Groups[1].Value.ToLowerInvariant();
        if (tag.EndsWith("/>", StringComparison.Ordinal) || name == "br")
        {
            continue;
        }

        if (tag.StartsWith("</", StringComparison.Ordinal))
        {
            if (!stack.TryPop(out var open) || open != name)
            {
                return false;
            }
        }
        else
        {
            stack.Push(name);
        }
    }

    return stack.Count == 0;
}

static bool ParsesAsMarkup(string text)
{
    try
    {
        _ = new Markup(text);
        return true;
    }
    catch (InvalidOperationException)
    {
        return false;
    }
}

static bool ValidFormat(string text)
{
    // Composite format rules: {{ and }} are literal braces; every other { opens an item that
    // closes at the next } with no nested {; a lone } is invalid.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting#escape-braces
    for (var i = 0; i < text.Length; i++)
    {
        if (text[i] == '}')
        {
            if (i + 1 < text.Length && text[i + 1] == '}')
            {
                i++;
                continue;
            }

            return false;
        }

        if (text[i] == '{')
        {
            if (i + 1 < text.Length && text[i + 1] == '{')
            {
                i++;
                continue;
            }

            var close = text.IndexOfAny(['{', '}'], i + 1);
            if (close < 0 || text[close] == '{' || !Tokens.FormatItem.IsMatch(text[(i + 1)..close]))
            {
                return false;
            }

            i = close;
        }
    }

    return true;
}

static List<string> SpectreTags(string text)
{
    // [[ and ]] escape literal brackets. Markdown labels such as [Refresh](command:...)
    // and ordinary bracketed words such as [redacted] are not Spectre styles.
    // https://spectreconsole.net/markup
    var tags = new List<string>();
    foreach (Match match in Tokens.Brackets.Matches(text))
    {
        var tag = match.Groups["tag"].Value;
        if (match.Groups["tag"].Success && !text.AsSpan(match.Index + match.Length).StartsWith("(") &&
            (tag == "/" || (tag.Length > 0 && Style.TryParse(tag.TrimStart('/'), out _))))
        {
            tags.Add(tag);
        }
    }

    return tags;
}

static bool Balanced(IEnumerable<string> tags)
{
    var stack = new Stack<string>();
    foreach (var tag in tags)
    {
        if (tag.StartsWith('/'))
        {
            if (!stack.TryPop(out var open) || (tag != "/" && tag[1..] != open))
            {
                return false;
            }
        }
        else
        {
            stack.Push(tag);
        }
    }

    return stack.Count == 0;
}

static bool Escaped(string text, int index)
{
    var backslashes = 0;
    while (index - backslashes > 0 && text[index - backslashes - 1] == '\\')
    {
        backslashes++;
    }

    return backslashes % 2 == 1;
}

// Whether a line is a fence depends on its Markdown container (list items, block quotes, tabs,
// indented code), and a closer needs at least as many backticks and no info string, so "```fin"
// doesn't close a block. Let a CommonMark parser decide instead of approximating those rules.
// https://spec.commonmark.org/0.31.2/#fenced-code-blocks
static (int Count, bool Open) CodeBlocks(string text)
{
    if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal))
    {
        return (0, false);
    }

    var blocks = Markdown.Parse(text).Descendants<FencedCodeBlock>().ToArray();
    return (blocks.Length, blocks.Any(block => block.ClosingFencedCharCount == 0));
}

static int EmptyLinkLabels(string text) =>
    LinkSpans(text).Count(link => link.Complete && text[(link.LabelStart + 1)..(link.Start - 2)].Trim().Length == 0);

// Even after VS Code's import accepts a translation, compare the destinations: it only checks the
// links it renders, so an unclosed "[Usuń](command:y" still shows as literal text. Preserve the
// image marker in "![label](url)": replacing a link with an image breaks its click behavior.
// No English string uses a link title, so an added title is reported as part of the destination.
static IEnumerable<string> LinkTargets(string text) =>
    LinkSpans(text).Select(link =>
        (link.LabelStart > 0 && text[link.LabelStart - 1] == '!' && !Escaped(text, link.LabelStart - 1) ? "!" : "") +
        text[link.Start..link.End] + (link.Complete ? "" : Tokens.IncompleteLink));

static string WithoutLinkTargets(string text)
{
    var result = new StringBuilder(text);
    foreach (var link in LinkSpans(text).Reverse())
    {
        result.Remove(link.Start, link.End - link.Start);
    }

    return result.ToString();
}

static IEnumerable<(int LabelStart, int Start, int End, bool Complete)> LinkSpans(string text)
{
    // Markdown: [translated label](command:aspire-vscode.add), including nested
    // parentheses in URLs and backslash-escaped parentheses. Keep the destination verbatim.
    // Markdown treats "\[" and "\]" as literal text, and a stray "]" can't close a later
    // "[", so track unescaped openers and ignore a "]" with no opener.
    // Link-shaped text inside a code span, such as `[docs](https://example.test)`, is literal.
    var code = Tokens.Verbatim[0].Pattern.Matches(text).Select(match => (match.Index, End: match.Index + match.Length)).ToArray();
    var openers = new Stack<int>();
    var links = new List<(int LabelStart, int Start, int End, bool Complete)>();
    for (var i = 0; i < text.Length; i++)
    {
        // Markdown parses inline content one paragraph at a time, so a blank line closes every
        // open label: "[la\n\ndocumentación](url)" renders as plain text, not a link.
        if (text[i] == '\n' && Regex.IsMatch(text.AsSpan(i + 1), @"\A[ \t]*\r?\n"))
        {
            openers.Clear();
            continue;
        }

        if (Escaped(text, i) || (text[i] != '[' && text[i] != ']') || code.Any(span => i >= span.Index && i < span.End))
        {
            continue;
        }

        if (text[i] == '[')
        {
            openers.Push(i);
            continue;
        }

        var opened = openers.TryPop(out var labelStart);
        if (i + 1 >= text.Length || text[i + 1] != '(')
        {
            continue;
        }

        var start = i + 2;
        var depth = 1;
        var end = start;
        for (; end < text.Length && depth > 0; end++)
        {
            if (text[end] == '\\')
            {
                end++;
            }
            else if (text[end] == '(')
            {
                depth++;
            }
            else if (text[end] == ')')
            {
                depth--;
            }
        }

        // A link needs an unmatched '[' before "](" and a closing ')'. Mark broken shapes so
        // "Añadir](command:x)" or "[Añadir](command:x" doesn't match the source destination.
        var closed = depth == 0;
        links.Add((opened ? labelStart : i, start, closed ? end - 1 : Math.Min(end, text.Length), opened && closed));
        i = closed ? end - 1 : text.Length;
    }

    return links;
}

// Find resources whose references all visibly produce plain text: option and argument descriptions
// (including Description = string.Format(CultureInfo.CurrentCulture, Strings.Help, "--flag")),
// Console.WriteLine(Strings.Hint), or Strings.Hint.EscapeMarkup(). Error results and display calls
// escape unless they opt in, so CommandResult.Failure(code, Strings.Error) and
// InteractionService.DisplayError(Strings.Error) are plain too, but not with errorMessageHasMarkup: true,
// allowMarkup: true or a positional true. Keep checking unclassified uses.
static HashSet<string> PlainTextResources(string workspace, string? headCommit)
{
    const string Pattern = @"[A-Za-z]+Strings\.[A-Za-z0-9_]+";
    // git grep exits 1 when nothing matches, for example in a checkout without the CLI.
    // Other errors must be reported rather than silently treating every resource as markup.
    var text = headCommit is null
        ? GitCore(workspace, true, ["grep", "--untracked", "-h", "-E", Pattern, "--", "src/Aspire.Cli/", ":!*.Designer.cs"])
        : GitCore(workspace, true, ["grep", "-h", "-E", Pattern, headCommit, "--", "src/Aspire.Cli/", ":!*.Designer.cs"]);

    var plain = new HashSet<string>(StringComparer.Ordinal);
    var other = new HashSet<string>(StringComparer.Ordinal);
    const string FormatPrefix = @"(?:string\.Format\(\s*(?:CultureInfo\.\w+\s*,\s*)?)?";
    const string PlainPrefix = @"(?:\bDescription\s*=\s*|\bConsole\.Write(?:Line)?\s*\(\s*|\bCommandResult\.Failure\(\s*[^,()]+,\s*|\.Display(?:Error|Warning|SubtleMessage)\(\s*|\.DisplayMessage\(\s*[^,()]+,\s*)";
    // git grep prints one line per match, so an opt-in on a later line of a multi-line call is missed.
    const string MarkupOptIn = @"(?=[^\r\n]*(?:\b(?:allowMarkup|errorMessageHasMarkup)\s*:\s*true\b|,\s*true\s*[,)]))";
    foreach (Match use in Regex.Matches(text, $@"(?:(?<plain>{PlainPrefix})|(?<escapeCall>\bMarkup\.Escape\s*\(\s*))?{FormatPrefix}\b(?<key>{Pattern})\b(?<escaped>(?=\s*\.EscapeMarkup\(\)))?(?<markup>{MarkupOptIn})?"))
    {
        var isPlain = use.Groups["escapeCall"].Success || use.Groups["escaped"].Success
            || (use.Groups["plain"].Success && !use.Groups["markup"].Success);
        (isPlain ? plain : other).Add(use.Groups["key"].Value);
    }

    plain.ExceptWith(other);
    return plain;
}

static string[] Fields(string text) => text.Split('\0', StringSplitOptions.RemoveEmptyEntries);

static byte[] GitBytes(string workspace, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.ArgumentList.Add("--no-pager");
    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start) ?? throw new CheckException("could not start git");
    var error = process.StandardError.ReadToEndAsync();
    using var output = new MemoryStream();
    process.StandardOutput.BaseStream.CopyTo(output);
    process.WaitForExit();
    if (process.ExitCode != 0)
    {
        throw new CheckException($"git {string.Join(' ', arguments)} failed: {error.GetAwaiter().GetResult().Trim()}");
    }

    return output.ToArray();
}

static string Git(string workspace, params string[] arguments) => GitCore(workspace, false, arguments);

static string GitCore(string workspace, bool allowNoMatch, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
    start.ArgumentList.Add("--no-pager");
    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    try
    {
        using var process = Process.Start(start) ?? throw new CheckException("could not start git");
        // Drain both streams concurrently so large catalogs cannot fill a pipe and deadlock.
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !(allowNoMatch && process.ExitCode == 1))
        {
            throw new CheckException($"git {string.Join(' ', arguments)} failed: {error.GetAwaiter().GetResult().Trim()}");
        }

        return output;
    }
    catch (System.ComponentModel.Win32Exception error)
    {
        throw new CheckException($"could not start git: {error.Message}");
    }
}

// Mirrors restoreLinkTargets in extension/gulpfile.js, which `yarn run localize` runs on the VS Code
// manifest strings. Keep the two in sync; the checker only uses this when that function exists.
static class VsCodeImport
{
    // JavaScript's \s, which differs from .NET's (JS includes U+FEFF and excludes U+0085).
    // https://tc39.es/ecma262/#sec-white-space
    private const string Space = @"[\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]";
    private const string NotSpaceOrParen = @"[^)\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]";
    private static readonly char[] s_spaceChars = "\t\n\v\f\r \u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff".ToCharArray();

    // VS Code's parseLinkedText regex (src/vs/base/common/linkedText.ts), applied per line.
    private static readonly Regex s_rendered = new($$"""\[([^\]]+)\]\(((?:https?://|command:|file:){{NotSpaceOrParen}}+)(?: (["'])([^\n\r\u2028\u2029]+?)(\3))?\)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Repair candidates also accept full-width brackets and whitespace before '(', for example
    // "[Dodaj] (polecenie:aspire-vscode.add)" or "［追加］（command：aspire-vscode.add）".
    private static readonly Regex s_candidate = new(@"[\[［]((?:[^\[\]［］\n]|［[^\[\]［］\n]*］)*?)[\]］]" + Space + @"*[(（]([^()（）\[\]\n]*)[)）]");

    public static string? RestoreLinkTargets(string source, string translation)
    {
        var targets = RenderedLinkTargets(source);
        if (targets.Length == 0)
        {
            return translation;
        }

        var remaining = targets.ToList();
        var duplicate = false;
        var restored = s_candidate.Replace(translation, match =>
        {
            var candidate = match.Groups[2].Value;
            var index = remaining.FindIndex(target => Matches(candidate, target));
            if (index < 0)
            {
                duplicate |= targets.Any(target => Matches(candidate, target));
                return match.Value;
            }

            var target = remaining[index];
            remaining.RemoveAt(index);
            return $"[{match.Groups[1].Value}]({target})";
        });

        return !duplicate && RenderedLinkTargets(restored).SequenceEqual(targets, StringComparer.Ordinal) ? restored : null;
    }

    // A label that is only whitespace still renders a blank button, so it never matches an English target.
    public static string[] RenderedLinkTargets(string text) =>
        text.Split('\n')
            .SelectMany(line => s_rendered.Matches(line))
            .Select(match => match.Groups[1].Value.Trim(s_spaceChars).Length == 0 ? $"blank:{match.Groups[2].Value}" : match.Groups[2].Value)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool Matches(string candidate, string target)
    {
        var normalized = Regex.Replace(candidate, $"{Space}|：", match => match.Value == "：" ? ":" : "");
        if (normalized == target)
        {
            return true;
        }

        // A translated or reformatted scheme ("polecenie:", "command\u00a0:", "command：") followed
        // by the exact command ID.
        // JavaScript's /[\p{L}\p{M}-]/u matches code points, so check the scheme rune by rune
        // to accept supplementary letters such as U+10400.
        var scheme = Regex.Match(candidate, $@"^{Space}*(?<scheme>[^:：]+?){Space}*[:：]");
        return target.StartsWith("command:", StringComparison.Ordinal)
            && scheme.Success
            && scheme.Groups["scheme"].Value.EnumerateRunes().All(rune => rune.Value == '-' || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            && normalized[(normalized.IndexOf(':') + 1)..] == target["command:".Length..];
    }
}

static class Tokens
{
    public static readonly MarkdownPipeline DashboardHelpPipeline = CreateDashboardHelpPipeline();

    private static MarkdownPipeline CreateDashboardHelpPipeline()
    {
        // Match the link and block parsing in the dashboard's MarkdownProcessor. Its Aspire code
        // block extension only changes rendering, not whether a link is parsed.
        var autoLinks = new AutoLinkOptions { OpenInNewWindow = true, AllowDomainWithoutPeriod = true };
        autoLinks.ValidPreviousCharacters += "`";
        var builder = new MarkdownPipelineBuilder().DisableHtml().UseAutoLinks(autoLinks)
            .UseGridTables().UsePipeTables().UseEmphasisExtras();
        builder.BlockParsers.RemoveAll(parser => parser is IndentedCodeBlockParser);
        return builder.Build();
    }

    // These XLIFF 1.2 inline elements hold native code (e.g. <ph id="1">%s</ph>) that must not change;
    // <g>, <mrk>, and <sub> hold translatable text. https://docs.oasis-open.org/xliff/v1.2/os/xliff-core.html#Struct_InLine
    public static readonly HashSet<string> NativeCode = ["ph", "bpt", "ept", "it"];

    // Consume escaped braces first: {{0}} is literal, {{{name}}} contains {name}.
    // Composite items can include alignment and format, e.g. {0,-8:N2}.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
    private const string Item = @"(?:[0-9]+|[A-Za-z_][\w.]*) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?";

    // The text between an item's braces, for example "0", "name", "0,-8:N2"; "" and "0," are invalid.
    public static readonly Regex FormatItem = new($@"\A{Item}\z");

    public static readonly (string Kind, Regex Pattern)[] Exact =
    [
        // A VS Code variable like ${workspaceFolder} or ${env:PATH} also needs the '$'.
        ("placeholders", new($@"\{{\{{|(?<token>\$\{{[^{{}}\s]+\}})|\{{(?<token>{Item})\}}")),
        // Only real HTML elements: usage text such as `aspire <command>` and prose such as
        // <Log capture paused at {0}> is translatable.
        ("markup tags", new(@"(?<token></?(?:a|abbr|b|br|code|div|em|i|kbd|li|ol|p|pre|span|strong|sub|sup|u|ul)(?:\s+[\w-]+(?:=(?:""[^""]*""|'[^']*'|[^\s>]+))?)*\s*/?>)", RegexOptions.IgnoreCase)),
    ];

    // Outside backticks, a literal must still stand on its own: neither config\aspire.config.json
    // nor aspire.config.json.bak preserves aspire.config.json. A sentence-ending period is fine.
    private const string LiteralPrefix = @"(?<![./\\$@])(?<![\w-][:+]+)";
    private const string LiteralTrail = @"(?![.:+]*[\w/\\$@-]|[ \t]+-{1,2}[A-Za-z])";
    private const string CommandPrefix = @"(?:aspire|dotnet|npm|npx|docker|podman|az|git|wslc)\s+";

    // An undelimited command can be followed only by the end of the text or by clause punctuation,
    // including CJK and closing quote/bracket forms: "Ejecuta aspire init." and
    // "Ejecuta (aspire init) una vez." pass; "Ejecuta aspire init example" doesn't. After a space,
    // a quote or '.' can start an argument ("aspire init 'mi app'", "aspire init ."), so only
    // punctuation that can't, like the French spaced "aspire init !", may follow there.
    public const string UndelimitedCommandEnd = """(?=\z|[.,;:!?)\]}»›”’"'。、，；：！？）」』]|[ \t\p{Zs}]+(?:\z|[,;:!?)\]}»›”’。、，；：！？）」』]))""";
    private const string UrlText = """[^\s<>"'`“”«»\[\]]""";
    private const string UrlUserInfo = """[^\s<>"'`“”«»\[\]/?#@]""";
    private const string AdjacentFlagSeparator = "[、，と]";

    // A span closes at a backtick run of the same length, so ``foo`bar`` is one span.
    // A fence's language line isn't content. https://spec.commonmark.org/0.31.2/#code-spans
    public static readonly Regex CodeSpans = new(@"(?<!`)(?<t>`+)(?!`)(?:[A-Za-z]*\n(?=[\s\S]*?\n\k<t>))?(?<token>(?:(?!\k<t>)[\s\S])+?)(?<!`)\k<t>(?!`)");
    public static readonly Regex CommandStart = new($@"\A{CommandPrefix}");

    // Match the outer delimiter first: "dotnet run `pwd`" is one quoted command,
    // not a `pwd` span and two fragments of prose.
    public static readonly Regex CommandDelimiters = new(CodeSpans + "|" + string.Join("|",
        new[] { "''", "\"\"", "“”", "‘’", "«»", "‹›", "„“", "‚‘", "「」", "『』" }.Select(pair =>
            $@"{(pair == "''" ? @"(?<![\w\\])" : @"(?<!\\)")}{Regex.Escape(pair[..1])}[ \t\p{{Zs}}]*(?<token>{CommandPrefix}[^{Regex.Escape(pair[1..])}\r\n]+){Regex.Escape(pair[1..])}")));

    // Each source match must appear verbatim in the target between the lead and trail boundaries,
    // so a changed literal (--no--all, --allow, aspire ps2, aspire.html, aspire.dev:8443) isn't
    // accepted just because the source text is a substring of it.
    public static readonly (string Kind, Regex Pattern, string Lead, string Trail)[] Verbatim =
    [
        ("code spans", CodeSpans, "(?<![A-Za-z0-9_-])" + LiteralPrefix, LiteralTrail),
        // Match the complete option, including inline values like --all=false or --path="a b".
        // Keep internal periods so --all.extra can't satisfy --all; Matches trims a sentence-ending period.
        // Localized lists can have no spaces, e.g. --mcp=false、--all. Split only unquoted values.
        ("flags", new($$"""(?:(?<![\w-])|(?<={{AdjacentFlagSeparator}}))(?<token>(?<flag>)--[A-Za-z][A-Za-z0-9_.-]*(?:(?:=|:(?=\S))(?:"(?:\\.|[^"\\\r\n])*"|'[^'\r\n]*'|(?:(?!{{AdjacentFlagSeparator}}--[A-Za-z])[^\s`"'“”‘’«»‹›„‚「」『』<>()[\]])*))?)"""), "", ""),
        // Punctuation may end a sentence, but "https://aspire.dev..bak" and
        // "https://aspire.dev$test" both continue the URL. See RFC 3986 section 2.2
        // for delimiters that can appear in a URL: https://www.rfc-editor.org/rfc/rfc3986#section-2.2
        // Include brackets only around an IP literal host, e.g. http://[::1]:18888.
        ("URLs", new($$"""(?<token>(?<url>)https?://(?:(?:{{UrlUserInfo}}*@)?\[{{UrlText}}+\]{{UrlText}}*|{{UrlText}}+))"""), "", @"(?![.:,;!?)]*[A-Za-z0-9/_~%#=&+(@$*\\-])"),
        // Commands quoted in source text, for example 'aspire config list --all'. The target may
        // use language-specific quotes, so only the command itself is compared.
        ("commands", new($$"""(?<q>['"])(?<token>{{CommandPrefix}}(?:(?!\k<q>)[^\r\n])+)\k<q>"""), @"(?<![\w-])" + LiteralPrefix, LiteralTrail),
    ];

    public const string IncompleteLink = " (incomplete link)";

    public static readonly Regex Brackets = new(@"\[\[|\]\]|\[(?<tag>[^\[\]\r\n]*)\]");
}

// RendersMarkup marks CLI strings that the CLI may pass to Spectre even without tags in the
// English text (for example, a caller wraps the resource in [yellow]...[/]). Strings with only
// recognized plain-text or explicitly escaped uses aren't marked.
// RepairsLinkTargets marks the VS Code manifest section (original="package") when the checked
// revision's import has the repair: `yarn run localize`
// restores every Markdown link destination from the English source on import and drops the
// translation if the links still don't match (see extension/gulpfile.js), so a translated
// destination never reaches users. Runtime strings (original="bundle") aren't repaired.
sealed record Entry(string Id, string Language, string Source, string? Target, string SourceInline, string TargetInline, string? State, bool RendersMarkup, bool VsCodeManifest, bool RepairsLinkTargets);
sealed class CheckException(string message) : Exception(message);
