// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Checks translator notes on added or changed neutral RESX strings.
//
//   dotnet run eng/scripts/check-resx-translator-notes.cs -- --base <commit> [--head <commit>]
//
// Run from anywhere in the repository. --base is the commit to compare against (use the merge
// base for PR changes). --head is the commit to check; without it, the working tree is checked,
// including untracked RESX files.
//
// Exit codes: 0 when every new or changed string has a note that mentions its placeholders,
// 1 when any finding is reported, and 2 when the check can't run.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

const string ResxPathspec = ":(glob)src/**/*.resx";

string? baseArgument = null;
string? headArgument = null;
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
        default:
            return Usage($"unexpected argument '{args[i]}'");
    }
}

if (baseArgument is null)
{
    return Usage("--base is required");
}

List<string> findings;
try
{
    var workspace = Encoding.UTF8.GetString(Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n');
    var baseCommit = ResolveCommit(workspace, baseArgument);
    var headCommit = headArgument is null ? null : ResolveCommit(workspace, headArgument);
    findings = Check(workspace, baseCommit, headCommit);
}
catch (CheckException error)
{
    Console.Error.WriteLine($"RESX translator note check could not run: {error.Message}");
    return 2;
}

foreach (var finding in findings)
{
    Console.Error.WriteLine(finding);
}

return findings.Count > 0 ? 1 : 0;

static int Usage(string error)
{
    Console.Error.WriteLine($"RESX translator note check could not run: {error}.");
    Console.Error.WriteLine("Usage: dotnet run eng/scripts/check-resx-translator-notes.cs -- --base <commit> [--head <commit>]");
    return 2;
}

static string ResolveCommit(string workspace, string revision) =>
    Encoding.UTF8.GetString(Git(workspace, "rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}")).Trim();

static List<string> Check(string workspace, string baseCommit, string? headCommit)
{
    var paths = ChangedPaths(workspace, baseCommit, headCommit);
    var findings = new List<string>();
    if (paths.Count == 0)
    {
        return findings;
    }

    var headPaths = headCommit is null ? null : GitFields(workspace, "ls-tree", "-rz", "--name-only", headCommit, "--", "src").ToHashSet(StringComparer.Ordinal);
    foreach (var (path, oldPath) in paths.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        // The shared Directory.Build.targets uses designer pairs to identify neutral RESX. This
        // also supports dotted names such as Errors.Validation.resx without guessing locale
        // suffixes. Log what is skipped so a passing run shows which changed files weren't checked.
        var designer = Path.ChangeExtension(path, ".Designer.cs");
        var hasDesigner = headPaths?.Contains(designer) ?? File.Exists(Path.Combine(workspace, designer));
        if (!hasDesigner)
        {
            Console.WriteLine($"Skipped {path}: no {designer}, so it isn't a neutral source RESX.");
            continue;
        }

        var currentBytes = headCommit is null
            ? File.ReadAllBytes(Path.Combine(workspace, path))
            : Git(workspace, "cat-file", "blob", $"{headCommit}:{path}");
        var previous = oldPath is null
            ? []
            : ReadEntries(oldPath, Git(workspace, "cat-file", "blob", $"{baseCommit}:{oldPath}"));

        foreach (var (key, (value, note)) in ReadEntries(path, currentBytes))
        {
            // Compare decoded values verbatim: whitespace inside <value> can be visible.
            if (previous.TryGetValue(key, out var old) && old.Value == value)
            {
                continue;
            }

            if (note.Length == 0)
            {
                findings.Add($"{path}:{key}: missing translator context; add a non-empty <comment>.");
                continue;
            }

            var missing = PlaceholderIndices(value);
            missing.ExceptWith(PlaceholderIndices(note));
            if (missing.Count > 0)
            {
                var placeholders = string.Join(", ", missing.OrderBy(index => index.Length).ThenBy(index => index, StringComparer.Ordinal).Select(index => $"{{{index}}}"));
                findings.Add($"{path}:{key}: translator note does not mention {placeholders}.");
            }
        }
    }

    return findings;
}

// Maps each added, modified, or renamed RESX path to the base path it is compared with
// (null when the file is new).
static Dictionary<string, string?> ChangedPaths(string workspace, string baseCommit, string? headCommit)
{
    string[] revisions = headCommit is null ? [baseCommit] : [baseCommit, headCommit];
    var fields = GitFields(workspace, ["diff", "--name-status", "-z", "--find-renames", "--diff-filter=AMR", .. revisions, "--", ResxPathspec]);
    var changes = new Dictionary<string, string?>(StringComparer.Ordinal);

    // --name-status -z emits fields separated by NUL:
    //   M\0src/A/Strings.resx\0
    //   A\0src/A/New.resx\0
    //   R100\0src/A/Old.resx\0src/A/Renamed.resx\0
    for (var i = 0; i < fields.Count;)
    {
        var status = fields[i++];
        var path = fields[i++];
        if (status.StartsWith('R'))
        {
            changes[fields[i++]] = path;
        }
        else
        {
            changes[path] = status == "A" ? null : path;
        }
    }

    if (headCommit is null)
    {
        foreach (var path in GitFields(workspace, "ls-files", "-z", "--others", "--exclude-standard", "--", ResxPathspec))
        {
            // An untracked path can still exist in the base, for example after `git rm --cached`
            // or a staged deletion followed by recreating the file. `git diff <base>` omits it when
            // its contents match, so compare it with the same-path base catalog instead of treating
            // every entry as new.
            changes.TryAdd(path, ExistsInCommit(workspace, baseCommit, path) ? path : null);
        }
    }

    return changes;
}

static bool ExistsInCommit(string workspace, string commit, string path) =>
    RunGit(workspace, ["cat-file", "-e", $"{commit}:{path}"]).ExitCode == 0;

static Dictionary<string, (string Value, string Note)> ReadEntries(string path, byte[] contents)
{
    XDocument document;
    try
    {
        using var stream = new MemoryStream(contents);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        document = XDocument.Load(reader);
    }
    catch (Exception error) when (error is XmlException or ArgumentException or NotSupportedException)
    {
        throw new CheckException($"{path}: {error.Message}");
    }

    var root = document.Root;
    if (root?.Name.LocalName != "root")
    {
        throw new CheckException($"{path}: expected a RESX <root> element");
    }

    var entries = new Dictionary<string, (string Value, string Note)>(StringComparer.Ordinal);
    foreach (var entry in root.Elements("data"))
    {
        var resourceType = ((string?)entry.Attribute("type") ?? "System.String").Split(',', 2)[0];
        if (resourceType != "System.String" || entry.Attribute("mimetype") is not null)
        {
            continue;
        }

        var key = (string?)entry.Attribute("name");
        if (string.IsNullOrEmpty(key))
        {
            throw new CheckException($"{path}: found a <data> entry without a name");
        }

        var value = (string?)entry.Element("value");
        if (value is null || entries.ContainsKey(key))
        {
            throw new CheckException($"{path}:{key}: expected one string entry with a <value>");
        }

        entries[key] = (value, ((string?)entry.Element("comment") ?? "").Trim());
    }

    return entries;
}

static HashSet<string> PlaceholderIndices(string text)
{
    var indices = new HashSet<string>(StringComparer.Ordinal);
    foreach (Match match in FormatItem.Pattern.Matches(text))
    {
        if (match.Groups[1].Success)
        {
            var index = match.Groups[1].Value.TrimStart('0');
            indices.Add(index.Length == 0 ? "0" : index);
        }
    }

    return indices;
}

static List<string> GitFields(string workspace, params string[] arguments)
{
    var output = Encoding.UTF8.GetString(Git(workspace, arguments));
    var fields = output.Split('\0').ToList();
    // Every -z field ends with NUL, so the final split segment is always empty.
    fields.RemoveAt(fields.Count - 1);
    return fields;
}

static byte[] Git(string workspace, params string[] arguments)
{
    var (exitCode, output, error) = RunGit(workspace, arguments);
    if (exitCode != 0)
    {
        throw new CheckException($"git {string.Join(' ', arguments)} exited with {exitCode}: {error.Trim()}");
    }

    return output;
}

static (int ExitCode, byte[] Output, string Error) RunGit(string workspace, string[] arguments)
{
    var startInfo = new ProcessStartInfo("git")
    {
        WorkingDirectory = workspace,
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
        using var process = Process.Start(startInfo) ?? throw new CheckException("could not start git");
        // Read both streams concurrently to avoid a deadlock when a pipe buffer fills.
        var errorTask = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        return (process.ExitCode, output.ToArray(), errorTask.GetAwaiter().GetResult());
    }
    catch (System.ComponentModel.Win32Exception error)
    {
        throw new CheckException($"could not start git: {error.Message}");
    }
}

static partial class FormatItem
{
    // Match .NET composite format items such as {0,-8:N2}. Consume escaped opening braces
    // first: {{0}} is literal, while {{{1:D}}} contains an item for index 1.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
    [GeneratedRegex(@"\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}")]
    public static partial Regex Pattern { get; }
}

sealed class CheckException(string message) : Exception(message);
