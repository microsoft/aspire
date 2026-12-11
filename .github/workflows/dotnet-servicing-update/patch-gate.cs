#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/dotnet-servicing-update.md.
//
// Deterministic gate that runs in the safe_outputs job, which checks out the trusted base branch,
// before the create_pull_request handler applies the agent's patch. The agent may only move
// existing .NET servicing pins forward, so the gate fails the job unless:
//
//   * every changed file is listed in the workflow's `allowed-files` (no new, deleted, renamed,
//     binary, or mode-changed files),
//   * every changed line is replaced by a line that is identical except for version numbers and
//     40-character commit SHAs,
//   * every changed version keeps its major.minor, moves strictly forward, and belongs to a .NET
//     package or property, or equals a detected .NET runtime or SDK version, and
//   * the PR title matches the fixed template.
//
// Anything else (a new package source, an MSBuild property, script text, a downgrade, a
// third-party package bump) cannot pass, regardless of what the content the agent read told it.

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args is not [var patchDirectory, var agentOutputPath, var targetsPath, var workflowPath])
{
    Console.Error.WriteLine("Usage: dotnet run patch-gate.cs -- <patch-directory> <agent-output-json> <targets-json> <workflow-md>");
    return 2;
}

GateResult result;
try
{
    result = PatchGate.Run(patchDirectory, agentOutputPath, targetsPath, PatchGate.ReadAllowedFiles(workflowPath));
}
catch (Exception error) when (error is InvalidDataException or IOException)
{
    Console.Error.WriteLine($"::error::.NET servicing patch gate failed: {error.Message}");
    return 1;
}

if (result.Violations.Count > 0)
{
    // Names only files and reason codes, never the rejected text.
    Console.Error.WriteLine($"::error::.NET servicing patch gate failed: {string.Join("; ", result.Violations.Select(v => $"{v.Path} {v.Reason}"))}");
    return 1;
}

Console.WriteLine($".NET servicing patch gate passed for {result.Outputs} output(s) and {result.Patches} patch file(s).");
return 0;

internal sealed record Violation(string Path, string Reason);

internal sealed record GateResult(int Outputs, int Patches, IReadOnlyList<Violation> Violations);

internal sealed class ChangeBlock
{
    public List<string> Removed { get; } = [];

    public List<string> Added { get; } = [];
}

internal sealed class FileDiff(string? oldPath, string? newPath, bool supported)
{
    public string? OldPath { get; } = oldPath;

    public string? NewPath { get; } = newPath;

    public bool Supported { get; set; } = supported;

    public HashSet<string> Headers { get; } = [];

    public int Hunks { get; set; }

    public List<ChangeBlock> Blocks { get; } = [];
}

internal static partial class PatchGate
{
    // The frontmatter of dotnet-servicing-update.md lists one path per line:
    //   create-pull-request:
    //     ...
    //     allowed-files:
    //       - Directory.Packages.props
    //       - eng/Version.Details.xml
    // gh-aw's create_pull_request handler enforces the same list.
    [GeneratedRegex(@"^    allowed-files:\n(?<items>(?:      - [^\n]+\n)+)", RegexOptions.Multiline)]
    private static partial Regex AllowedFilesBlock();

    /// <summary>
    /// Reads <c>safe-outputs.create-pull-request.allowed-files</c> from the workflow source in the
    /// trusted checkout, so the gate and the handler share one list.
    /// </summary>
    public static IReadOnlySet<string> ReadAllowedFiles(string workflowPath)
    {
        var block = AllowedFilesBlock().Match(File.ReadAllText(workflowPath).ReplaceLineEndings("\n"));
        if (!block.Success)
        {
            throw new InvalidDataException($"allowed-files was not found in {Path.GetFileName(workflowPath)}.");
        }

        return block.Groups["items"].Value
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line["      - ".Length..].Trim())
            .ToHashSet(StringComparer.Ordinal);
    }

    // The title the agent emits; the handler prepends the configured `title-prefix`.
    // Example: "Update .NET servicing dependencies to 10.0.17 and 11.0.2"
    [GeneratedRegex(@"\AUpdate \.NET servicing dependencies to [0-9]+\.[0-9]+\.[0-9]+(?: and [0-9]+\.[0-9]+\.[0-9]+)*\z")]
    public static partial Regex PrTitle();

    // Either a commit SHA as recorded in eng/Version.Details.xml (<Sha>d203...a3f9</Sha>) or a three-
    // or four-part version (10.0.16, 11.0.101, 7.1.2). A prerelease suffix such as -beta.26577.3 is
    // not part of the token, so it must be identical on both sides. Explicit ASCII classes keep
    // non-ASCII digits and letters (and a byte-order mark) in the compared text.
    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9a-f]{40}(?![0-9A-Za-z])|(?<![0-9A-Za-z_.])[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?![0-9A-Za-z_.])")]
    private static partial Regex Token();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")]
    private static partial Regex Sha();

    [GeneratedRegex(@"\b(?:Include|Update|Name)=""(?<id>[^""]+)""")]
    private static partial Regex PackageItem();

    [GeneratedRegex(@"\A\s*<(?<name>[A-Za-z_][\w.-]*)>")]
    private static partial Regex PropertyElement();

    [GeneratedRegex(@"\AFrom [0-9a-f]{40} Mon Sep 17 00:00:00 2001\z")]
    private static partial Regex CommitHeader();

    [GeneratedRegex(@"\Adiff --git a/(?<old>\S+) b/(?<new>\S+)\z")]
    private static partial Regex DiffHeader();

    [GeneratedRegex(@"\Aindex [0-9a-f]{7,64}\.\.[0-9a-f]{7,64} 100644\z")]
    private static partial Regex IndexHeader();

    [GeneratedRegex(@"\A@@ -[0-9]+(?:,(?<old>[0-9]+))? \+[0-9]+(?:,(?<new>[0-9]+))? @@")]
    private static partial Regex HunkHeader();

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:\.windows\.[0-9]+| \(Apple Git-[0-9]+\))?\z")]
    private static partial Regex GitVersionTrailer();

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex StableVersion();

    private static (string Shape, List<(bool IsSha, string Value)> Tokens) Tokenize(string line)
    {
        var tokens = new List<(bool IsSha, string Value)>();
        var shape = Token().Replace(line, match =>
        {
            var isSha = Sha().IsMatch(match.Value);
            tokens.Add((isSha, match.Value));
            return isSha ? "\0SHA\0" : "\0VERSION\0";
        });
        return (shape, tokens);
    }

    // Compares unbounded digit strings without overflow.
    private static int CompareNumbers(string left, string right)
    {
        left = left.TrimStart('0');
        right = right.TrimStart('0');
        return left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);
    }

    /// <summary>A servicing move keeps major.minor and increases the remaining parts.</summary>
    public static bool IsServicingIncrease(string from, string to)
    {
        var before = from.Split('.');
        var after = to.Split('.');
        if (before.Length != after.Length || CompareNumbers(before[0], after[0]) != 0 || CompareNumbers(before[1], after[1]) != 0)
        {
            return false;
        }

        for (var index = 2; index < before.Length; index++)
        {
            var comparison = CompareNumbers(after[index], before[index]);
            if (comparison != 0)
            {
                return comparison > 0;
            }
        }

        return false;
    }

    /// <summary>
    /// The allowed files also pin third-party packages (Npgsql, xUnit, OpenTelemetry, ...), which
    /// servicing must not move. A version may change only on a line that names a .NET package or
    /// property, or, on lines that name nothing (global.json, test code, Dockerfiles), only to one
    /// of the detected .NET runtime or SDK versions:
    /// <code>
    /// &lt;PackageVersion Include="Microsoft.Data.SqlClient" Version="7.1.2" /&gt;   package
    /// &lt;Dependency Name="System.Text.Json" Version="11.0.2"&gt;                    package
    /// &lt;SystemTextJsonNet10Version&gt;10.0.17&lt;/SystemTextJsonNet10Version&gt;        property
    /// &lt;BlazorSdkImageTag&gt;11.0.102&lt;/BlazorSdkImageTag&gt;                         property
    /// FROM mcr.microsoft.com/dotnet/sdk:11.0.102 AS build                     target only
    /// </code>
    /// </summary>
    private static bool IsServicingSubject(string line, string version, IReadOnlySet<string> targets)
    {
        if (PackageItem().Match(line) is { Success: true } item)
        {
            return item.Groups["id"].Value.StartsWith("Microsoft.", StringComparison.Ordinal)
                || item.Groups["id"].Value.StartsWith("System.", StringComparison.Ordinal);
        }

        if (PropertyElement().Match(line) is { Success: true } property)
        {
            return Regex.IsMatch(property.Groups["name"].Value, @"\A(?:Microsoft|System|DotNet|Blazor)");
        }

        return targets.Contains(version);
    }

    /// <summary>Returns null when <paramref name="head"/> is an allowed replacement of <paramref name="base"/>, otherwise a reason code.</summary>
    public static string? CheckLinePair(string @base, string head, IReadOnlySet<string> targets)
    {
        var left = Tokenize(@base);
        var right = Tokenize(head);
        if (left.Shape != right.Shape)
        {
            return "non-version-change";
        }

        var changed = false;
        for (var index = 0; index < left.Tokens.Count; index++)
        {
            var (isSha, from) = left.Tokens[index];
            var to = right.Tokens[index].Value;
            if (from == to)
            {
                continue;
            }

            changed = true;
            if (isSha)
            {
                continue;
            }

            if (!IsServicingIncrease(from, to))
            {
                return "version-not-servicing-increase";
            }

            if (!IsServicingSubject(head, to, targets))
            {
                return "version-not-servicing-pin";
            }
        }

        return changed ? null : "non-version-change";
    }

    /// <summary>
    /// Parses <c>git format-patch</c> output (the <c>am</c> transport) into per-file change blocks:
    /// <code>
    /// From 0123...cdef Mon Sep 17 00:00:00 2001
    /// From: ...
    /// Subject: [PATCH] Update .NET servicing dependencies to 10.0.17 and 11.0.2
    ///
    /// ---
    ///  global.json | 2 +-
    /// diff --git a/global.json b/global.json
    /// index 1111111..2222222 100644
    /// --- a/global.json
    /// +++ b/global.json
    /// @@ -2,3 +2,3 @@
    ///    "sdk": {
    /// -    "version": "11.0.101",
    /// +    "version": "11.0.102",
    /// --
    /// 2.43.0
    /// </code>
    /// Hunk bodies are consumed by the counts in their <c>@@</c> header, so a hunk can never absorb
    /// the next <c>diff --git</c> header. Any file header other than the expected <c>index</c>,
    /// <c>---</c>, and <c>+++</c> lines (new file, deleted file, rename, mode change, binary) marks
    /// that file diff as unsupported.
    /// </summary>
    public static List<FileDiff> ParsePatch(string patchText)
    {
        var diffs = new List<FileDiff>();
        FileDiff? current = null;
        var lines = patchText.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (CommitHeader().IsMatch(line))
            {
                current = null;
                continue;
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var header = DiffHeader().Match(line);
                current = new FileDiff(header.Success ? header.Groups["old"].Value : null, header.Success ? header.Groups["new"].Value : null, header.Success);
                diffs.Add(current);
                continue;
            }

            if (current is null)
            {
                continue;
            }

            var hunk = HunkHeader().Match(line);
            if (!hunk.Success)
            {
                var header = IndexHeader().IsMatch(line) ? "index"
                    : line == $"--- a/{current.OldPath}" ? "old"
                    : line == $"+++ b/{current.NewPath}" ? "new"
                    : null;
                if (header is not null && current.Hunks == 0 && current.Headers.Add(header))
                {
                    continue;
                }

                // Allow only the format-patch signature separator and git version trailer.
                if (current.Hunks == 0 || !(line is "-- " or "" || GitVersionTrailer().IsMatch(line)))
                {
                    current.Supported = false;
                }

                continue;
            }

            current.Hunks++;
            var oldRemaining = hunk.Groups["old"].Success ? int.Parse(hunk.Groups["old"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
            var newRemaining = hunk.Groups["new"].Success ? int.Parse(hunk.Groups["new"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
            ChangeBlock? block = null;
            while ((oldRemaining > 0 || newRemaining > 0) && index + 1 < lines.Length)
            {
                var body = lines[index + 1];
                var marker = body.Length > 0 ? body[0] : ' ';
                if (marker == ' ')
                {
                    block = null;
                    oldRemaining--;
                    newRemaining--;
                }
                else if (marker is '-' or '+')
                {
                    if (block is null || (marker == '-' && block.Added.Count > 0))
                    {
                        block = new ChangeBlock();
                        current.Blocks.Add(block);
                    }

                    (marker == '-' ? block.Removed : block.Added).Add(body[1..]);
                    _ = marker == '-' ? oldRemaining-- : newRemaining--;
                }
                else
                {
                    // `\ No newline at end of file` or anything else unexpected.
                    current.Supported = false;
                    break;
                }

                index++;
            }

            if (oldRemaining != 0 || newRemaining != 0)
            {
                current.Supported = false;
            }
        }

        foreach (var diff in diffs)
        {
            diff.Supported &= diff.Headers.Count == 3 && diff.Hunks > 0;
        }

        return diffs;
    }

    public static List<Violation> CheckPatch(string patchText, IReadOnlySet<string> targets, IReadOnlySet<string> allowedFiles)
    {
        var violations = new List<Violation>();
        var diffs = ParsePatch(patchText);
        if (diffs.Count == 0)
        {
            violations.Add(new("(patch)", "empty-patch"));
        }

        foreach (var diff in diffs)
        {
            var file = diff.NewPath ?? diff.OldPath ?? "(unknown)";
            if (!diff.Supported || diff.OldPath != diff.NewPath)
            {
                violations.Add(new(file, "unsupported-file-diff"));
                continue;
            }

            if (!allowedFiles.Contains(file))
            {
                violations.Add(new(file, "file-not-allowed"));
                continue;
            }

            foreach (var block in diff.Blocks)
            {
                if (block.Removed.Count != block.Added.Count)
                {
                    violations.Add(new(file, "added-or-removed-lines"));
                    break;
                }

                var reason = block.Removed.Select((line, index) => CheckLinePair(line, block.Added[index], targets)).FirstOrDefault(reason => reason is not null);
                if (reason is not null)
                {
                    violations.Add(new(file, reason));
                    break;
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// Reads the runtime and SDK versions from the detect.cs output that the safe_outputs job
    /// regenerates from trusted code. A missing file yields no targets, so lines that do not name a
    /// .NET package or property cannot change (fail closed).
    /// </summary>
    public static HashSet<string> ReadTargets(string targetsPath)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        if (targetsPath.Length == 0 || !File.Exists(targetsPath))
        {
            return targets;
        }

        foreach (var line in JsonNode.Parse(File.ReadAllText(targetsPath))?["lines"] as JsonArray ?? [])
        {
            foreach (var name in (string[])["targetRuntime", "targetSdk"])
            {
                if (line?[name] is JsonValue value && value.TryGetValue<string>(out var version) && StableVersion().IsMatch(version))
                {
                    targets.Add(version);
                }
            }
        }

        return targets;
    }

    /// <summary>
    /// The workflow uses the <c>am</c> patch transport, so the <c>aw-*.patch</c> files under
    /// <paramref name="patchDirectory"/> are exactly what the handler applies; a bundle would bypass
    /// this check, so it fails the gate instead.
    /// </summary>
    public static GateResult Run(string patchDirectory, string agentOutputPath, string targetsPath, IReadOnlySet<string> allowedFiles)
    {
        var violations = new List<Violation>();
        var targets = ReadTargets(targetsPath);
        var items = agentOutputPath.Length > 0 && File.Exists(agentOutputPath)
            ? (JsonNode.Parse(File.ReadAllText(agentOutputPath))?["items"] as JsonArray ?? [])
                .Where(item => item?["type"] is JsonValue type && type.TryGetValue<string>(out var t) && t == "create_pull_request")
                .ToList()
            : [];
        foreach (var item in items)
        {
            var title = item?["title"] is JsonValue value && value.TryGetValue<string>(out var t) ? t.Trim() : null;
            if (title is null || !PrTitle().IsMatch(title))
            {
                violations.Add(new("(title)", "title-not-template"));
            }
        }

        var names = Directory.Exists(patchDirectory)
            ? Directory.GetFiles(patchDirectory)
                .Select(Path.GetFileName)
                .Where(name => name!.StartsWith("aw-", StringComparison.Ordinal) && (name.EndsWith(".patch", StringComparison.Ordinal) || name.EndsWith(".bundle", StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];
        foreach (var name in names)
        {
            if (name!.EndsWith(".bundle", StringComparison.Ordinal))
            {
                violations.Add(new(name, "bundle-transport"));
                continue;
            }

            violations.AddRange(CheckPatch(File.ReadAllText(Path.Combine(patchDirectory, name), Encoding.UTF8), targets, allowedFiles));
        }

        if (items.Count > 0 && names.Count == 0)
        {
            violations.Add(new("(patch)", "missing-patch"));
        }

        return new(items.Count, names.Count, violations);
    }
}
