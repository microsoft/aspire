// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Reports translation coverage for the repository's translation catalogs.
//
//   dotnet run eng/scripts/report-translation-coverage.cs -- [--root <dir>] [--markdown <file>] [--json <file>]
//
// --root is the repository to read (default: the Git repository containing the current directory).
// Without --markdown or --json, the Markdown report is written to standard output. The report only
// depends on the files on disk (and the Git commit, when there is one), so the same tree always
// produces the same output.
//
// These are source counts. They don't prove that wording is right, that translations are packaged,
// or that a product loads them at runtime.
//
// Exit codes: 0 when the report is written and 2 when a catalog can't be read.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

// The Visual Studio language set used by Arcade's XliffTasks and the VS Code OneLoc export
// (see extension/gulpfile.js).
string[] languages = ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];

string? rootArgument = null;
string? markdownPath = null;
string? jsonPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--root" when i + 1 < args.Length:
            rootArgument = args[++i];
            break;
        case "--markdown" when i + 1 < args.Length:
            markdownPath = args[++i];
            break;
        case "--json" when i + 1 < args.Length:
            jsonPath = args[++i];
            break;
        default:
            Console.Error.WriteLine($"Translation coverage report could not run: unexpected argument '{args[i]}'.");
            Console.Error.WriteLine("Usage: dotnet run eng/scripts/report-translation-coverage.cs -- [--root <dir>] [--markdown <file>] [--json <file>]");
            return 2;
    }
}

try
{
    var root = Path.GetFullPath(rootArgument ?? GitOutput(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel") ?? Directory.GetCurrentDirectory());
    if (!Directory.Exists(Path.Combine(root, "src")) && !Directory.Exists(Path.Combine(root, "extension")))
    {
        // An empty report would look like valid data with zero coverage, so refuse to write one.
        throw new CatalogException($"{root} has neither a src nor an extension directory");
    }

    // Catalogs are read from disk, so record whether they differ from the commit they're reported against.
    var commit = GitOutput(root, "rev-parse", "HEAD");
    var hasLocalChanges = commit is not null && GitOutput(root, "status", "--porcelain", "--", "src", "extension") is not null;
    var report = new Report(languages, commit, hasLocalChanges);
    ResxCatalogs.Collect(root, report);
    VsCodeCatalog.Collect(root, report);
    TemplateCatalogs.Collect(root, report);

    var markdown = Output.Markdown(report);
    var json = Output.Json(report);
    if (markdownPath is null && jsonPath is null)
    {
        Console.Write(markdown);
    }

    if (markdownPath is not null)
    {
        File.WriteAllText(markdownPath, markdown);
    }

    if (jsonPath is not null)
    {
        File.WriteAllText(jsonPath, json);
    }

    return 0;
}
catch (Exception error) when (error is CatalogException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Translation coverage report could not run: {error.Message}");
    return 2;
}

static string? GitOutput(string directory, params string[] arguments)
{
    var startInfo = new ProcessStartInfo("git")
    {
        WorkingDirectory = directory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    try
    {
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        // Read both streams concurrently to avoid a deadlock when a pipe buffer fills.
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        errorTask.GetAwaiter().GetResult();
        return process.ExitCode == 0 && output.Length > 0 ? output : null;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        // The report doesn't need Git; it only records the commit when one is available.
        return null;
    }
}

enum State
{
    Current,
    Provisional,
    Outdated,
    Missing,
    Unverified,
}

// Caveat is set when a product's catalog counts are known not to reach users, so readers don't take
// them as shipped coverage.
sealed record Product(string Name, string Kind, int Order, string? Caveat = null);

sealed record UnusedEntry(string Product, string Catalog, string Key, string Reason);

sealed record OrphanedTranslations(string Product, string Catalog, string Language, int Count);

sealed class Counts
{
    public int[] States { get; } = new int[Enum.GetValues<State>().Length];

    public int SignedOff { get; set; }

    public int Total => States.Sum();

    public void Add(Counts other)
    {
        for (var i = 0; i < States.Length; i++)
        {
            States[i] += other.States[i];
        }

        SignedOff += other.SignedOff;
    }
}

sealed class ProductCoverage(Product product)
{
    public Product Product { get; } = product;

    public SortedSet<string> Catalogs { get; } = new(StringComparer.Ordinal);

    public int Keys { get; set; }

    public SortedDictionary<string, Counts> Languages { get; } = new(StringComparer.Ordinal);

    public Counts Totals()
    {
        var totals = new Counts();
        foreach (var counts in Languages.Values)
        {
            totals.Add(counts);
        }

        return totals;
    }
}

sealed class Report(string[] languages, string? commit, bool hasLocalChanges)
{
    private readonly Dictionary<string, ProductCoverage> _products = new(StringComparer.Ordinal);

    public string[] Languages { get; } = languages;

    public string? Commit { get; } = commit;

    public bool HasLocalChanges { get; } = hasLocalChanges;

    public List<UnusedEntry> Unused { get; } = [];

    public List<OrphanedTranslations> Orphaned { get; } = [];

    public IEnumerable<ProductCoverage> Products =>
        _products.Values.OrderBy(p => p.Product.Order).ThenBy(p => p.Product.Name, StringComparer.Ordinal);

    public ProductCoverage AddCatalog(Product product, string catalog, int keys)
    {
        if (!_products.TryGetValue(product.Name, out var coverage))
        {
            coverage = new ProductCoverage(product);
            foreach (var language in Languages)
            {
                coverage.Languages[language] = new Counts();
            }

            _products[product.Name] = coverage;
        }

        coverage.Catalogs.Add(catalog);
        coverage.Keys += keys;
        return coverage;
    }
}

// Shared rules for XLIFF 1.2 translation units.
// https://docs.oasis-open.org/xliff/v1.2/os/xliff-core.html#state
static class Xliff
{
    public sealed record Unit(string Source, string? Target, string? State);

    // Arcade XliffTasks and the VS Code export both write units like:
    //   <trans-unit id="Key">
    //     <source>English text {0}</source>
    //     <target state="translated">Translated text {0}</target>
    //   </trans-unit>
    // A unit can also omit <target> or use state="new" until it is translated.
    // stateWhenMissing applies to a <target> without a state attribute. XLIFF 1.2 leaves it undefined;
    // XliffTasks treats it as "new" (XElementExtensions.GetTargetState).
    // https://github.com/dotnet/arcade/blob/65c499e0d476a6fc4bc78cdca4df9f6e9308b6f2/src/Microsoft.DotNet.XliffTasks/Model/XElementExtensions.cs#L50-L55
    // original limits the result to one <file original="..."> section; null reads every section.
    public static Dictionary<string, Unit> Read(string path, string? stateWhenMissing, string? original = null)
    {
        var document = LoadXml(path);
        var units = new Dictionary<string, Unit>(StringComparer.Ordinal);
        var files = document.Descendants().Where(e => e.Name.LocalName == "file" && (original is null || (string?)e.Attribute("original") == original));
        foreach (var unit in files.SelectMany(file => file.Descendants().Where(e => e.Name.LocalName == "trans-unit")))
        {
            var id = (string?)unit.Attribute("id");
            var source = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "source");
            if (string.IsNullOrEmpty(id) || source is null)
            {
                throw new CatalogException($"{path}: found a <trans-unit> without an id or <source>");
            }

            var target = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "target");
            if (!units.TryAdd(id, new Unit(source.Value, target?.Value, target is null ? null : (string?)target.Attribute("state") ?? stateWhenMissing)))
            {
                throw new CatalogException($"{path}:{id}: found more than one <trans-unit> with this id");
            }
        }

        return units;
    }

    // current: translated, final, or signed-off, and the unit's source matches today's English.
    // provisional: needs-review-translation and the source matches.
    // outdated: a translation exists but the source no longer matches, or it needs another review.
    // missing: no unit, no target text, or a new/needs-translation state.
    // unverified: a VS Code target with no state, so the catalog doesn't say whether it was translated.
    public static State Classify(string english, Unit? unit)
    {
        if (unit is null || string.IsNullOrEmpty(unit.Target) || unit.State is "new" or "needs-translation")
        {
            return State.Missing;
        }

        if (Normalize(unit.Source) != Normalize(english))
        {
            return State.Outdated;
        }

        return unit.State switch
        {
            "translated" or "final" or "signed-off" => State.Current,
            "needs-review-translation" => State.Provisional,
            null => State.Unverified,
            _ => State.Outdated,
        };
    }

    // XLIFF 1.2 defines signed-off as reviewed and approved; final only ends the workflow. Neither says
    // who reviewed it, so this is the closest catalog signal, not proof of fluent review.
    public static bool IsSignedOff(State state, Unit? unit) =>
        state == State.Current && unit?.State == "signed-off";

    // Empty English strings, such as a template post-action with no manual instructions, have nothing
    // to translate. They are left out of the totals but still count as known keys for orphan checks.
    public static IEnumerable<KeyValuePair<string, string>> Translatable(IEnumerable<KeyValuePair<string, string>> english) =>
        english.Where(pair => pair.Value.Length > 0);

    public static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    public static XDocument LoadXml(string path)
    {
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (Exception error) when (error is XmlException or IOException or ArgumentException or NotSupportedException)
        {
            throw new CatalogException($"{path}: {error.Message}");
        }
    }

    public static void Count(Report report, ProductCoverage coverage, string catalog, IReadOnlyDictionary<string, string> english, string language, Dictionary<string, Unit>? units)
    {
        var counts = coverage.Languages[language];
        foreach (var (key, value) in Translatable(english))
        {
            Unit? unit = null;
            units?.TryGetValue(key, out unit);
            var state = Classify(value, unit);
            counts.States[(int)state]++;
            if (IsSignedOff(state, unit))
            {
                counts.SignedOff++;
            }
        }

        var orphaned = units?.Keys.Count(key => !english.ContainsKey(key)) ?? 0;
        if (orphaned > 0)
        {
            report.Orphaned.Add(new OrphanedTranslations(coverage.Product.Name, catalog, language, orphaned));
        }
    }
}

// RESX catalogs under src/ and the Arcade XliffTasks files next to them:
//   src/Aspire.Cli/Resources/InteractionServiceStrings.resx
//   src/Aspire.Cli/Resources/xlf/InteractionServiceStrings.de.xlf
static class ResxCatalogs
{
    private static readonly HashSet<string> s_skippedDirectories = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git" };

    public static void Collect(string root, Report report)
    {
        var src = Path.Combine(root, "src");
        if (!Directory.Exists(src))
        {
            return;
        }

        var files = EnumerateFiles(src).ToList();
        var languages = report.Languages.ToHashSet(StringComparer.Ordinal);

        // Group locale XLF files by the neutral RESX they translate.
        var xlfByCatalog = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.EndsWith(".xlf", StringComparison.Ordinal) && Path.GetFileName(Path.GetDirectoryName(f)) == "xlf"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var dot = name.LastIndexOf('.');
            if (dot <= 0 || !languages.Contains(name[(dot + 1)..]))
            {
                continue;
            }

            var resx = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(file))!, name[..dot] + ".resx");
            if (!xlfByCatalog.TryGetValue(resx, out var locales))
            {
                xlfByCatalog[resx] = locales = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            locales[name[(dot + 1)..]] = file;
        }

        // A RESX is a translation source when it has a designer class or XLIFF files. Locale RESX
        // files such as Strings.de.resx have neither.
        var catalogs = new SortedSet<string>(xlfByCatalog.Keys.Where(File.Exists), StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.EndsWith(".resx", StringComparison.Ordinal)))
        {
            if (File.Exists(Path.ChangeExtension(file, ".Designer.cs")))
            {
                catalogs.Add(file);
            }
        }

        var references = new CodeReferences(src, files);
        foreach (var resx in catalogs)
        {
            var relative = Relative(root, resx);
            var product = ProductFor(relative);
            var english = ReadResx(resx);
            var coverage = report.AddCatalog(product, relative, Xliff.Translatable(english).Count());
            xlfByCatalog.TryGetValue(resx, out var locales);
            foreach (var language in report.Languages)
            {
                var units = locales is not null && locales.TryGetValue(language, out var xlf) ? Xliff.Read(xlf, stateWhenMissing: "new") : null;
                Xliff.Count(report, coverage, relative, english, language, units);
            }

            var className = DesignerClassName(resx);
            foreach (var key in english.Keys.Where(key => !references.IsReferenced(resx, className, key)))
            {
                report.Unused.Add(new UnusedEntry(product.Name, relative, key, $"no static reference to {className}.{key} or \"{key}\" in source code"));
            }
        }

        // XLF files whose neutral RESX no longer exists still ship nothing, but they are leftovers that
        // OneLoc may keep translating.
        foreach (var (resx, locales) in xlfByCatalog.Where(pair => !File.Exists(pair.Key)))
        {
            var relative = Relative(root, resx);
            foreach (var (language, xlf) in locales.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var count = Xliff.Read(xlf, stateWhenMissing: "new").Count;
                if (count > 0)
                {
                    report.Orphaned.Add(new OrphanedTranslations(ProductFor(relative).Name, relative, language, count));
                }
            }
        }
    }

    public static Product ProductFor(string relativePath)
    {
        // src/<Project>/... maps to a product. Packages other than the CLI, dashboard, core Hosting,
        // and templates are reported individually by package name.
        var project = relativePath.Split('/')[1];
        return project switch
        {
            "Aspire.Cli" => new Product("CLI", "cli", 0),
            "Aspire.Dashboard" => new Product("Dashboard", "dashboard", 1),
            "Aspire.Hosting" => new Product("Hosting core", "hosting", 2),
            "Aspire.ProjectTemplates" => new Product("Project templates", "templates", 6),
            _ => new Product(project, "package", 3),
        };
    }

    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    public static IEnumerable<string> EnumerateFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(directory).Where(d => !s_skippedDirectories.Contains(Path.GetFileName(d))))
        {
            foreach (var file in EnumerateFiles(child))
            {
                yield return file;
            }
        }
    }

    private static SortedDictionary<string, string> ReadResx(string path)
    {
        var root = Xliff.LoadXml(path).Root;
        if (root?.Name.LocalName != "root")
        {
            throw new CatalogException($"{path}: expected a RESX <root> element");
        }

        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in root.Elements("data"))
        {
            // Count only what XliffTasks sends for translation: it skips entries with any type or
            // mimetype, WinForms designer metadata, {Locked} strings, and blank values.
            // https://github.com/dotnet/arcade/blob/65c499e0d476a6fc4bc78cdca4df9f6e9308b6f2/src/Microsoft.DotNet.XliffTasks/Model/ResxDocument.cs#L16-L48
            if (entry.Attribute("type") is not null || entry.Attribute("mimetype") is not null)
            {
                continue;
            }

            var key = (string?)entry.Attribute("name");
            var value = (string?)entry.Element("value");
            if (string.IsNullOrEmpty(key) || value is null || entries.ContainsKey(key))
            {
                throw new CatalogException($"{path}:{key}: expected one named string entry with a <value>");
            }

            if (key.StartsWith(">>", StringComparison.Ordinal) || key.EndsWith(".LayoutSettings", StringComparison.Ordinal)
                || (string?)entry.Element("comment") == "{Locked}" || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            entries[key] = value;
        }

        return entries;
    }

    private static string DesignerClassName(string resx)
    {
        var designer = Path.ChangeExtension(resx, ".Designer.cs");
        if (File.Exists(designer))
        {
            var match = Regex.Match(File.ReadAllText(designer), @"^\s*(?:public|internal)\s+(?:static\s+)?(?:partial\s+)?class\s+(\w+)", RegexOptions.Multiline);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        var name = Path.GetFileNameWithoutExtension(resx);
        return name[(name.LastIndexOf('.') + 1)..];
    }
}

// Finds static references to RESX keys. Designer properties are used as `Strings.Key`,
// `nameof(Resources.Columns.Key)`, or `Loc[nameof(Columns.Key)]`; a few call sites look a key up by
// name, such as `ResourceManager.GetString("Key")`. A key with neither form is reported as unused.
// Keys built at runtime from string concatenation will be reported too, so treat the list as leads.
sealed class CodeReferences
{
    private static readonly Regex s_dottedName = new(@"[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)+", RegexOptions.Compiled);
    private static readonly Regex s_comment = new(@"""(?:\\.|[^""\\\n])*""|//[^\n]*|/\*.*?\*/", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex s_literal = new("\"([A-Za-z_]\\w*)\"", RegexOptions.Compiled);

    // Files often alias a designer class:
    //   using MetricsResources = Aspire.Dashboard.Resources.Metrics;
    //   Loc[nameof(MetricsResources.MetricsInstrumentTypeGauge)]
    // Files can also import a designer class and use its keys directly:
    //   using static Aspire.Dashboard.Resources.Resources;
    //   nameof(ResourcesDetailsContainerArgumentsProperty)
    private static readonly Regex s_usingStatic = new(@"\busing\s+static\s+(?:global::)?([\w.]+)\s*;", RegexOptions.Compiled);
    private static readonly Regex s_identifier = new(@"\b[A-Za-z_]\w*\b", RegexOptions.Compiled);

    private static readonly Regex s_alias = new(@"\busing\s+(\w+)\s*=\s*(?:global::)?([\w.]+)\s*;", RegexOptions.Compiled);

    private readonly HashSet<string> _memberAccesses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _aliasesByClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _identifiersByStaticImport = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _literalsByProject = new(StringComparer.Ordinal);
    private readonly string _src;

    public CodeReferences(string src, IEnumerable<string> files)
    {
        _src = src;
        foreach (var file in files.Where(IsCode))
        {
            var text = WithoutComments(File.ReadAllText(file));
            foreach (Match match in s_dottedName.Matches(text))
            {
                var parts = match.Value.Split('.').Select(part => part.Trim()).ToArray();
                for (var i = 0; i + 1 < parts.Length; i++)
                {
                    _memberAccesses.Add($"{parts[i]}.{parts[i + 1]}");
                }
            }

            foreach (Match match in s_alias.Matches(text))
            {
                var target = match.Groups[2].Value;
                var className = target[(target.LastIndexOf('.') + 1)..];
                if (!_aliasesByClass.TryGetValue(className, out var aliases))
                {
                    _aliasesByClass[className] = aliases = new HashSet<string>(StringComparer.Ordinal);
                }

                aliases.Add(match.Groups[1].Value);
            }

            HashSet<string>? identifiers = null;
            foreach (Match match in s_usingStatic.Matches(text))
            {
                var target = match.Groups[1].Value;
                var className = target[(target.LastIndexOf('.') + 1)..];
                identifiers ??= s_identifier.Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
                if (!_identifiersByStaticImport.TryGetValue(className, out var imported))
                {
                    _identifiersByStaticImport[className] = imported = new HashSet<string>(StringComparer.Ordinal);
                }

                imported.UnionWith(identifiers);
            }

            var project = ProjectOf(file);
            if (!_literalsByProject.TryGetValue(project, out var literals))
            {
                _literalsByProject[project] = literals = new HashSet<string>(StringComparer.Ordinal);
            }

            foreach (Match match in s_literal.Matches(text))
            {
                literals.Add(match.Groups[1].Value);
            }
        }
    }

    public bool IsReferenced(string resx, string className, string key)
    {
        if (_memberAccesses.Contains($"{className}.{key}")
            || (_aliasesByClass.TryGetValue(className, out var aliases) && aliases.Any(alias => _memberAccesses.Contains($"{alias}.{key}")))
            || (_identifiersByStaticImport.TryGetValue(className, out var imported) && imported.Contains(key)))
        {
            return true;
        }

        // String lookups are only matched within the owning project and src/Shared, because common
        // words such as "Name" appear as literals everywhere.
        return Literals(ProjectOf(resx)).Contains(key) || Literals("Shared").Contains(key);
    }

    private HashSet<string> Literals(string project) =>
        _literalsByProject.TryGetValue(project, out var literals) ? literals : [];

    private string ProjectOf(string path) => Path.GetRelativePath(_src, path).Replace('\\', '/').Split('/')[0];

    // Drop C# comments so names in XML docs, such as <param name="Type">, don't count as references.
    // Strings are matched first so "http://example" keeps the rest of its line. Verbatim and raw
    // strings aren't parsed exactly; at worst that hides a comment-only name, which is still a lead.
    private static string WithoutComments(string text) =>
        s_comment.Replace(text, match => match.Value[0] == '/' ? " " : match.Value);

    private static bool IsCode(string path) =>
        (path.EndsWith(".cs", StringComparison.Ordinal) && !path.EndsWith(".Designer.cs", StringComparison.Ordinal))
        || path.EndsWith(".razor", StringComparison.Ordinal)
        || path.EndsWith(".cshtml", StringComparison.Ordinal);
}

// The VS Code extension keeps English in package.nls.json and translations in loc/xlf:
//   extension/package.nls.json                    { "command.add": "Add an integration", ... }
//   extension/loc/xlf/aspire-vscode.de.xlf        <trans-unit id="command.add">...
// Keys that start with aspire-vscode.strings. mirror the runtime strings exported from
// src/loc/strings.ts. Translating them in this catalog doesn't prove the extension shows them.
static class VsCodeCatalog
{
    private const string RuntimePrefix = "aspire-vscode.strings.";
    private const string Catalog = "extension/package.nls.json";
    private const string PackageSection = "package";
    private const string BundleSection = "bundle";

    public static void Collect(string root, Report report)
    {
        var extension = Path.Combine(root, "extension");
        var nlsPath = Path.Combine(extension, "package.nls.json");
        if (!File.Exists(nlsPath))
        {
            return;
        }

        var english = ReadNls(nlsPath);
        var manifest = english.Where(pair => !pair.Key.StartsWith(RuntimePrefix, StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);
        var manifestProduct = new Product("VS Code manifest", "vscode-manifest", 4);
        var manifestCoverage = report.AddCatalog(manifestProduct, Catalog, Xliff.Translatable(manifest).Count());

        // vscode.l10n.t reads l10n/bundle.l10n.<lang>.json, which the import (gulpfile.js importL10n) writes
        // from a <file original="bundle"> section of the locale XLF. When the English reference has that
        // section, count runtime strings from it; its unit IDs are l10n-dev hashes, so the English text
        // comes from each unit's <source>:
        //   <file original="bundle"><body>
        //     <trans-unit id="++CODE++3f2a..."><source xml:lang="en">No AppHost found ...</source></trans-unit>
        // Without it, the runtime strings only exist as the aspire-vscode.strings.* copy in package.nls.json.
        // Nothing reads those translations at runtime, so the row is labeled to say so.
        var referencePath = Path.Combine(extension, "loc", "aspire-vscode.xliff");
        var bundle = File.Exists(referencePath) ? Xliff.Read(referencePath, stateWhenMissing: null, BundleSection) : [];
        var fromBundle = bundle.Count > 0;
        var runtime = fromBundle
            ? bundle.ToDictionary(unit => unit.Key, unit => unit.Value.Source, StringComparer.Ordinal)
            : english.Where(pair => pair.Key.StartsWith(RuntimePrefix, StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);
        var runtimeCatalog = fromBundle ? "extension/loc/aspire-vscode.xliff" : Catalog;
        var runtimeProduct = fromBundle
            ? new Product("VS Code runtime strings", "vscode-runtime", 5)
            : new Product("VS Code runtime strings", "vscode-runtime", 5, "translated in the catalog but not loaded at runtime");
        var runtimeCoverage = report.AddCatalog(runtimeProduct, runtimeCatalog, Xliff.Translatable(runtime).Count());

        foreach (var language in report.Languages)
        {
            var xlf = Path.Combine(extension, "loc", "xlf", $"aspire-vscode.{language}.xlf");
            var catalog = $"extension/loc/xlf/aspire-vscode.{language}.xlf";
            var package = File.Exists(xlf) ? Xliff.Read(xlf, stateWhenMissing: null, PackageSection) : null;
            var runtimeUnits = !File.Exists(xlf) ? null
                : fromBundle ? Xliff.Read(xlf, stateWhenMissing: null, BundleSection)
                : package!.Where(u => runtime.ContainsKey(u.Key)).ToDictionary(StringComparer.Ordinal);
            Xliff.Count(report, manifestCoverage, Catalog, manifest, language, package?.Where(u => manifest.ContainsKey(u.Key)).ToDictionary(StringComparer.Ordinal));
            Xliff.Count(report, runtimeCoverage, runtimeCatalog, runtime, language, runtimeUnits);

            // Package units are orphaned when package.nls.json no longer has their key. A leftover
            // aspire-vscode.strings.* copy isn't loaded once the bundle section exists, so it counts too.
            var orphaned = package?.Keys.Count(key => !english.ContainsKey(key) || (fromBundle && key.StartsWith(RuntimePrefix, StringComparison.Ordinal))) ?? 0;
            if (orphaned > 0)
            {
                report.Orphaned.Add(new OrphanedTranslations("VS Code", catalog, language, orphaned));
            }
        }

        // package.json refers to manifest strings as "%key%".
        var packageJsonPath = Path.Combine(extension, "package.json");
        var packageJson = File.Exists(packageJsonPath) ? File.ReadAllText(packageJsonPath) : "";
        foreach (var key in manifest.Keys.Where(key => !packageJson.Contains($"\"%{key}%\"", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            report.Unused.Add(new UnusedEntry(manifestProduct.Name, Catalog, key, $"package.json doesn't reference %{key}%"));
        }

        // Runtime messages are vscode.l10n.t calls in src/loc/strings.ts, matched to the catalog by English
        // text because catalog IDs don't always follow export names. One export can hold several messages:
        //   export const noCsprojFound = vscode.l10n.t('No AppHost found in the current workspace.');
        //   export const errorMessage = (error: unknown) => vscode.l10n.t('Error: {0}', ...);
        //   export const launchingWithDirectory = (path: string, debug: boolean) => debug
        //       ? vscode.l10n.t('Launching Aspire debug session using directory {0}: ...', path)
        //       : vscode.l10n.t('Launching Aspire run session using directory {0}: ...', path);
        //   export const setUp = vscode.l10n.t({ message: 'Set Up', comment: 'Button label' });
        var stringsPath = Path.Combine(extension, "src", "loc", "strings.ts");
        var ownersByMessage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (File.Exists(stringsPath))
        {
            var text = File.ReadAllText(stringsPath);
            var exports = Regex.Matches(text, @"^export\s+(?:const|function)\s+([A-Za-z_$][\w$]*)", RegexOptions.Multiline);
            for (var i = 0; i < exports.Count; i++)
            {
                var end = i + 1 < exports.Count ? exports[i + 1].Index : text.Length;
                foreach (Match call in s_l10nCall.Matches(text[exports[i].Index..end]))
                {
                    var message = Unescape(call.Groups["text"].Value);
                    if (!ownersByMessage.TryGetValue(message, out var owners))
                    {
                        ownersByMessage[message] = owners = [];
                    }

                    owners.Add(exports[i].Groups[1].Value);
                }
            }
        }

        // An export is only used if production code refers to it, for example strings.noCsprojFound or
        // `import { noCsprojFound } from './loc/strings'`. Tests and strings.ts itself don't count.
        var src = Path.Combine(extension, "src");
        var identifiers = Directory.Exists(src)
            ? ResxCatalogs.EnumerateFiles(src)
                .Where(f => f.EndsWith(".ts", StringComparison.Ordinal) && f != stringsPath && !ResxCatalogs.Relative(src, f).StartsWith("test/", StringComparison.Ordinal))
                .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"[A-Za-z_$][\w$]*").Select(m => m.Value))
                .ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var (key, message) in runtime.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!ownersByMessage.TryGetValue(message, out var owners))
            {
                report.Unused.Add(new UnusedEntry(runtimeProduct.Name, runtimeCatalog, key, "no vscode.l10n.t call in src/loc/strings.ts uses this message"));
            }
            else if (!owners.Any(identifiers.Contains))
            {
                report.Unused.Add(new UnusedEntry(runtimeProduct.Name, runtimeCatalog, key, $"no production code under src/ uses {string.Join(" or ", owners.Distinct(StringComparer.Ordinal))}"));
            }
        }
    }

    // Matches the message of vscode.l10n.t('...'), ("..."), (`...`), or ({ message: '...' }).
    private static readonly Regex s_l10nCall = new(
        @"l10n\.t\(\s*(?:\{\s*message\s*:\s*)?(?<quote>['""`])(?<text>(?:\\.|(?!\k<quote>)[^\\])*)\k<quote>",
        RegexOptions.Compiled);

    // Undo JavaScript string escapes: 'Don\'t' is "Don't" and '$(warning)\u200A' ends in a hair space.
    private static string Unescape(string literal) =>
        Regex.Replace(literal, @"\\(u[0-9A-Fa-f]{4}|.)", match => match.Groups[1].Value switch
        {
            "n" => "\n",
            "t" => "\t",
            ['u', .. var hex] when hex.Length == 4 => ((char)Convert.ToInt32(hex, 16)).ToString(),
            var other => other,
        });

    // package.nls.json values are either strings or objects with a translator comment:
    //   "command.add": "Add an integration",
    //   "aspire-vscode.strings.yesLabel": { "message": "Yes", "comment": ["Button label"] }
    private static SortedDictionary<string, string> ReadNls(string path)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException error)
        {
            throw new CatalogException($"{path}: {error.Message}");
        }

        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in node as JsonObject ?? throw new CatalogException($"{path}: expected a JSON object"))
        {
            entries[key] = value switch
            {
                JsonValue text when text.TryGetValue<string>(out var message) => message,
                JsonObject entry when entry["message"] is JsonValue message && message.TryGetValue<string>(out var text) => text,
                _ => throw new CatalogException($"{path}:{key}: expected a string or an object with a message"),
            };
        }

        return entries;
    }
}

// dotnet new template strings, one JSON file per language with no translation state:
//   src/Aspire.ProjectTemplates/templates/aspire-starter/.template.config/localize/templatestrings.en.json
//   src/Aspire.ProjectTemplates/templates/aspire-starter/.template.config/localize/templatestrings.de.json
// A non-empty value is reported as unverified because the files can't say whether it was translated.
static class TemplateCatalogs
{
    public static void Collect(string root, Report report)
    {
        var templates = Path.Combine(root, "src", "Aspire.ProjectTemplates");
        if (!Directory.Exists(templates))
        {
            return;
        }

        var directories = ResxCatalogs.EnumerateFiles(templates)
            .Where(f => Path.GetFileName(f).StartsWith("templatestrings.", StringComparison.Ordinal) && Path.GetFileName(Path.GetDirectoryName(f)) == "localize")
            .Select(f => Path.GetDirectoryName(f)!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            var source = Path.Combine(directory, "templatestrings.en.json");
            var relative = ResxCatalogs.Relative(root, source);
            if (!File.Exists(source))
            {
                // Without an English catalog there's no template to translate; the language files are
                // leftovers, for example after a template is removed but its localize folder isn't.
                foreach (var language in report.Languages)
                {
                    var leftover = Path.Combine(directory, $"templatestrings.{language}.json");
                    var count = File.Exists(leftover) ? Read(leftover).Count : 0;
                    if (count > 0)
                    {
                        report.Orphaned.Add(new OrphanedTranslations(ResxCatalogs.ProductFor(relative).Name, ResxCatalogs.Relative(root, leftover), language, count));
                    }
                }

                continue;
            }

            var english = Read(source);
            var coverage = report.AddCatalog(ResxCatalogs.ProductFor(relative), relative, Xliff.Translatable(english).Count());
            foreach (var language in report.Languages)
            {
                var path = Path.Combine(directory, $"templatestrings.{language}.json");
                var translated = File.Exists(path) ? Read(path) : new SortedDictionary<string, string>(StringComparer.Ordinal);
                var counts = coverage.Languages[language];
                foreach (var (key, _) in Xliff.Translatable(english))
                {
                    var state = translated.TryGetValue(key, out var value) && value.Length > 0 ? State.Unverified : State.Missing;
                    counts.States[(int)state]++;
                }

                var orphaned = translated.Keys.Count(key => !english.ContainsKey(key));
                if (orphaned > 0)
                {
                    report.Orphaned.Add(new OrphanedTranslations(coverage.Product.Name, ResxCatalogs.Relative(root, path), language, orphaned));
                }
            }
        }
    }

    private static SortedDictionary<string, string> Read(string path)
    {
        try
        {
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new CatalogException($"{path}: expected a JSON object"))
            {
                values[key] = value is JsonValue text && text.TryGetValue<string>(out var message)
                    ? message
                    : throw new CatalogException($"{path}:{key}: expected a string");
            }

            return values;
        }
        catch (JsonException error)
        {
            throw new CatalogException($"{path}: {error.Message}");
        }
    }
}

static class Output
{
    private static readonly State[] s_states = Enum.GetValues<State>();

    public static string Markdown(Report report)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Translation coverage");
        builder.AppendLine();
        builder.AppendLine(report switch
        {
            { Commit: null } => "Source snapshot of the working tree.",
            { HasLocalChanges: true } => $"Source snapshot of the working tree at commit `{report.Commit}`, including uncommitted catalog changes.",
            _ => $"Source snapshot at commit `{report.Commit}`.",
        });
        builder.AppendLine();
        builder.AppendLine("These are source counts from the translation catalogs in the repository. They don't prove that wording is right, that a package ships the translations, or that a product loads them at runtime. Hardcoded text and text without a catalog isn't counted.");
        builder.AppendLine();
        builder.AppendLine("Hardcoded text has its own report-only tools: the dashboard Razor report ([#23200](https://github.com/microsoft/aspire/pull/23200)) and the C# report ([#23204](https://github.com/microsoft/aspire/pull/23204)). Their findings aren't included here.");
        builder.AppendLine();
        builder.AppendLine("- **Current:** the translation is marked `translated`, `final`, or `signed-off`, and its source matches today's English.");
        builder.AppendLine("- **Provisional:** marked `needs-review-translation` and its source matches today's English.");
        builder.AppendLine("- **Outdated:** a translation exists, but its source no longer matches the English, or it's marked for another review.");
        builder.AppendLine("- **Missing:** no translation, an empty one, or one marked `new`. A rise isn't always a regression: giving a string a new key to force retranslation makes it missing in every language until the OneLoc handback arrives.");
        builder.AppendLine("- **Unverified:** a translation exists without a translation state (project template strings, or a VS Code entry with no state), so it may still be English.");
        builder.AppendLine();
        builder.AppendLine(report.Products.Any(p => p.Product.Kind == "vscode-runtime" && p.Product.Caveat is not null)
            ? "VS Code runtime strings (`vscode.l10n.t` in `src/loc/strings.ts`) are mirrored in the manifest catalog (`package.nls.json`) as `aspire-vscode.strings.*`. The XLF files have no `bundle` section, so the extension doesn't ship an `l10n/bundle.l10n.<lang>.json`, `vscode.l10n.t` never reads those translations, and every runtime string shows in English. Their row counts catalog translations only, not shipped coverage."
            : "VS Code runtime strings (`vscode.l10n.t` in `src/loc/strings.ts`) are counted from the `bundle` section of the XLF files, which the build turns into `l10n/bundle.l10n.<lang>.json`.");
        builder.AppendLine();

        builder.AppendLine("## By product");
        builder.AppendLine();
        builder.AppendLine("Totals are entries across all languages: keys × languages.");
        builder.AppendLine();
        builder.AppendLine("| Product | Catalogs | Keys | Current | Provisional | Outdated | Missing | Unverified | Total | Current % |");
        builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        var grand = new Counts();
        foreach (var product in report.Products)
        {
            var totals = product.Totals();
            grand.Add(totals);
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Label(product.Product)} | {product.Catalogs.Count} | {product.Keys:N0} | {Cells(totals)} |");
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"| **All products** | | | {Cells(grand)} |");
        builder.AppendLine();

        builder.AppendLine("## By language");
        builder.AppendLine();
        builder.AppendLine("| Language | Current | Provisional | Outdated | Missing | Unverified | Total | Current % |");
        builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var (language, counts) in ByLanguage(report))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {language} | {Cells(counts)} |");
        }

        builder.AppendLine();

        builder.AppendLine("## Entries that aren't current, by product and language");
        builder.AppendLine();
        builder.AppendLine("Each cell counts provisional, outdated, missing, and unverified entries.");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"| Product | {string.Join(" | ", report.Languages)} |");
        builder.AppendLine(CultureInfo.InvariantCulture, $"|---|{string.Concat(report.Languages.Select(_ => "---:|"))}");
        foreach (var product in report.Products)
        {
            var cells = report.Languages.Select(language => (product.Languages[language].Total - product.Languages[language].States[(int)State.Current]).ToString("N0", CultureInfo.InvariantCulture));
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Label(product.Product)} | {string.Join(" | ", cells)} |");
        }

        builder.AppendLine();

        builder.AppendLine("## Fluent-reviewed samples");
        builder.AppendLine();
        var reviewed = grand.SignedOff;
        builder.AppendLine(string.Create(CultureInfo.InvariantCulture, $"The catalogs don't record who reviewed a translation, so fluent-reviewed samples tracked elsewhere aren't counted here. The closest catalog signal is the `signed-off` state (reviewed and approved in XLIFF 1.2): {reviewed:N0} current translations have it."));
        builder.AppendLine();

        builder.AppendLine("## Unused entries");
        builder.AppendLine();
        builder.AppendLine("English entries with no reference found in source. RESX keys looked up by a name built at runtime show up here too, so treat these as leads to check rather than entries to delete.");
        builder.AppendLine();
        if (report.Unused.Count == 0)
        {
            builder.AppendLine("None found.");
        }
        else
        {
            builder.AppendLine("| Product | Catalog | Key | Reason |");
            builder.AppendLine("|---|---|---|---|");
            foreach (var entry in SortedUnused(report))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"| {entry.Product} | `{entry.Catalog}` | `{entry.Key}` | {entry.Reason} |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Orphaned translations");
        builder.AppendLine();
        builder.AppendLine("Translated entries whose key isn't in the English catalog, including translation files left behind after their English catalog was removed.");
        builder.AppendLine();
        if (report.Orphaned.Count == 0)
        {
            builder.AppendLine("None found.");
        }
        else
        {
            builder.AppendLine("| Product | Catalog | Languages | Entries per language |");
            builder.AppendLine("|---|---|---|---|");
            foreach (var group in SortedOrphaned(report).GroupBy(o => (o.Product, Catalog: CatalogGroup(o.Catalog))))
            {
                var counts = group.Select(o => o.Count).Distinct().ToList();
                builder.AppendLine(CultureInfo.InvariantCulture, $"| {group.Key.Product} | `{group.Key.Catalog}` | {group.Count()} | {(counts.Count == 1 ? counts[0].ToString("N0", CultureInfo.InvariantCulture) : string.Join(", ", group.Select(o => string.Create(CultureInfo.InvariantCulture, $"{o.Language}: {o.Count:N0}"))))} |");
            }
        }

        // AppendLine uses Environment.NewLine; keep the report byte-identical across operating systems.
        return builder.ToString().ReplaceLineEndings("\n");
    }

    public static string Json(Report report)
    {
        var grand = new Counts();
        var products = new JsonArray();
        foreach (var product in report.Products)
        {
            var totals = product.Totals();
            grand.Add(totals);
            var languages = new JsonObject();
            foreach (var (language, counts) in product.Languages)
            {
                languages[language] = CountsJson(counts);
            }

            products.Add((JsonNode)new JsonObject
            {
                ["name"] = product.Product.Name,
                ["kind"] = product.Product.Kind,
                ["caveat"] = product.Product.Caveat,
                ["catalogs"] = new JsonArray([.. product.Catalogs.Select(c => (JsonNode)c)]),
                ["keys"] = product.Keys,
                ["totals"] = CountsJson(totals),
                ["languages"] = languages,
            });
        }

        var byLanguage = new JsonObject();
        foreach (var (language, counts) in ByLanguage(report))
        {
            byLanguage[language] = CountsJson(counts);
        }

        var document = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["commit"] = report.Commit,
            ["hasLocalChanges"] = report.HasLocalChanges,
            ["note"] = "Source counts from translation catalogs; not proof of wording, packaging, or runtime behavior.",
            ["languages"] = new JsonArray([.. report.Languages.Select(l => (JsonNode)l)]),
            ["totals"] = CountsJson(grand),
            ["products"] = products,
            ["byLanguage"] = byLanguage,
            ["signedOff"] = grand.SignedOff,
            ["unusedEntries"] = new JsonArray([.. SortedUnused(report).Select(u => (JsonNode)new JsonObject
            {
                ["product"] = u.Product,
                ["catalog"] = u.Catalog,
                ["key"] = u.Key,
                ["reason"] = u.Reason,
            })]),
            ["orphanedTranslations"] = new JsonArray([.. SortedOrphaned(report).Select(o => (JsonNode)new JsonObject
            {
                ["product"] = o.Product,
                ["catalog"] = o.Catalog,
                ["language"] = o.Language,
                ["entries"] = o.Count,
            })]),
        };

        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return document.ToJsonString(options).ReplaceLineEndings("\n") + "\n";
    }

    private static string Label(Product product) =>
        product.Caveat is null ? product.Name : $"{product.Name} ({product.Caveat})";

    private static string Cells(Counts counts)
    {
        var percent = counts.Total == 0 ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{100.0 * counts.States[(int)State.Current] / counts.Total:F1}%");
        return string.Create(CultureInfo.InvariantCulture, $"{string.Join(" | ", s_states.Select(s => counts.States[(int)s].ToString("N0", CultureInfo.InvariantCulture)))} | {counts.Total:N0} | {percent}");
    }

    private static JsonObject CountsJson(Counts counts)
    {
        var json = new JsonObject();
        foreach (var state in s_states)
        {
            json[JsonNamingPolicy.CamelCase.ConvertName(state.ToString())] = counts.States[(int)state];
        }

        json["total"] = counts.Total;
        json["signedOff"] = counts.SignedOff;
        return json;
    }

    private static IEnumerable<(string Language, Counts Counts)> ByLanguage(Report report)
    {
        foreach (var language in report.Languages)
        {
            var counts = new Counts();
            foreach (var product in report.Products)
            {
                counts.Add(product.Languages[language]);
            }

            yield return (language, counts);
        }
    }

    private static IEnumerable<UnusedEntry> SortedUnused(Report report) =>
        report.Unused.OrderBy(u => u.Product, StringComparer.Ordinal).ThenBy(u => u.Catalog, StringComparer.Ordinal).ThenBy(u => u.Key, StringComparer.Ordinal);

    private static IEnumerable<OrphanedTranslations> SortedOrphaned(Report report) =>
        report.Orphaned.OrderBy(o => o.Product, StringComparer.Ordinal).ThenBy(o => CatalogGroup(o.Catalog), StringComparer.Ordinal).ThenBy(o => o.Language, StringComparer.Ordinal);

    // Locale-specific file names (aspire-vscode.de.xlf, templatestrings.de.json) collapse to one row.
    private static string CatalogGroup(string catalog)
    {
        var match = Regex.Match(catalog, @"^(.*)\.[A-Za-z]{2}(?:-[A-Za-z]+)?\.(xlf|json)$");
        return match.Success ? $"{match.Groups[1].Value}.<lang>.{match.Groups[2].Value}" : catalog;
    }
}

sealed class CatalogException(string message) : Exception(message);
