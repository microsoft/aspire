// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Walks the workspace root filesystem and resolves a list of workspace glob
// patterns to actual member directories. Each candidate is checked for
// presence of a package.json (the marker for a JS package directory).
//
// Example:
//   root/
//     package.json
//     apps/
//       web/package.json
//       group/api/package.json
//     packages/
//       db/package.json
//     docs/README.md
//
//   patterns: ["apps/**", "packages/*", "!**/test/**"]
//   result:   ["apps/group/api", "apps/web", "packages/db"]
//
// This is the only filesystem-touching component of the workspace reader
// pipeline — the JSON/YAML parsers are pure.
//
// Glob semantics match what real workspace tooling supports: pnpm
// (https://pnpm.io/workspaces) and npm/yarn/bun (which resolve "workspaces"
// with minimatch) both accept the full vocabulary — recursive "**", a "*" that
// matches a single path segment, a "*" used inside a segment (e.g. "apps/*-svc"),
// literal paths, and "!"-prefixed negations that exclude matches. We delegate the
// matching to Microsoft.Extensions.FileSystemGlobbing's Matcher, which implements
// the same glob dialect, rather than reimplementing it.
//
// Two directory kinds are always pruned during the walk, before patterns are
// applied, because no package manager ever treats them as members:
//   - node_modules: installed dependencies carry package.json files; walking
//     them on a real repo would also be pathologically slow.
//   - dot-directories (".git", ".turbo", ".cache", ...): hidden tooling state.
//
// Directory links (symlinks on Unix, symlinks/junctions on Windows) are not
// followed. A link back to an ancestor (e.g. packages/shared-link -> ..) would
// otherwise recurse until the OS fails path resolution (ELOOP / path too long)
// and fail member discovery for the whole AppHost, and a link to a large
// external tree would be walked in full on every startup.

using Microsoft.Extensions.FileSystemGlobbing;

namespace Aspire.Hosting.JavaScript.Internal.Workspace;

internal static class WorkspacePatternExpander
{
    // The marker file that identifies a directory as a JS package, and the suffix we
    // append to each directory pattern so the glob matcher selects the package's manifest
    // (e.g. directory pattern "apps/**" becomes the file glob "apps/**/package.json").
    private const string PackageJsonFileName = "package.json";
    private const string PackageJsonSuffix = "/" + PackageJsonFileName;

    // Cap expanded patterns per input glob to avoid combinatorial blowup from deeply nested
    // or repeated brace groups.
    private const int MaxBraceExpansions = 1024;

    // Skip reparse points so directory links are never followed (see the file header).
    // Hidden/system are NOT skipped here (the default skips System and Hidden) because
    // dot-directory pruning is done by name, and a Windows-hidden folder can still be a member.
    private static readonly EnumerationOptions s_childDirectoryEnumerationOptions = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    /// <summary>
    /// Expands workspace glob patterns to forward-slash relative paths under
    /// <paramref name="rootPath"/>. Each result has a package.json.
    /// </summary>
    /// <returns>The resolved set of workspace directories, sorted ordinally.</returns>
    public static IReadOnlyList<string> Expand(string rootPath, IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(patterns);

        // Ordinal matching keeps results deterministic across platforms; workspace patterns
        // and directory names are conventionally lowercase, so case folding would only mask
        // mistakes rather than help.
        var matcher = new Matcher(StringComparison.Ordinal);
        var hasInclude = false;
        foreach (var rawPattern in patterns)
        {
            var pattern = rawPattern?.Trim() ?? string.Empty;
            if (pattern.Length == 0)
            {
                continue;
            }

            var negate = pattern[0] == '!';
            if (negate)
            {
                pattern = pattern[1..];
            }

            foreach (var expandedPattern in ExpandBraces(pattern))
            {
                var normalized = NormalizeDirectoryPattern(expandedPattern);
                if (normalized.Length == 0)
                {
                    continue;
                }

                // Match against the package manifest rather than the directory itself: a directory
                // only counts as a member when it actually contains a package.json.
                var fileGlob = normalized + PackageJsonSuffix;
                if (negate)
                {
                    matcher.AddExclude(fileGlob);
                }
                else
                {
                    matcher.AddInclude(fileGlob);
                    hasInclude = true;
                }
            }
        }

        // A declaration consisting solely of negations (or nothing) selects no members, the
        // same as pnpm/npm would resolve it.
        if (!hasInclude)
        {
            return [];
        }

        // Collect every candidate package directory once (node_modules and dot-dirs pruned),
        // then let the matcher filter that in-memory list. Matcher.Match operates purely on the
        // supplied relative paths, so no second filesystem walk happens here.
        var candidateManifests = new List<string>();
        CollectPackageManifests(new DirectoryInfo(rootPath), relativePrefix: string.Empty, candidateManifests);

        var results = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var match in matcher.Match(candidateManifests).Files)
        {
            // match.Path is the matched relative manifest path with forward slashes,
            // e.g. "apps/web/package.json"; the member directory is everything before the suffix.
            if (match.Path.EndsWith(PackageJsonSuffix, StringComparison.Ordinal))
            {
                results.Add(match.Path[..^PackageJsonSuffix.Length]);
            }
        }

        return [.. results];
    }

    // Expands bash/minimatch-style brace alternatives (e.g. "packages/{api,shared}",
    // "{apps,packages}/*", nested "packages/{apps/{web,api},libs/*}") before passing
    // patterns to FileSystemGlobbing.Matcher, which treats '{' and '}' literally.
    // Braces without a top-level comma or without a matching '}' are preserved literally.
    private static IReadOnlyList<string> ExpandBraces(string pattern)
    {
        if (!pattern.Contains('{', StringComparison.Ordinal))
        {
            return [pattern];
        }

        var results = new List<string>();
        ExpandBracesCore(pattern, results);
        return results;
    }

    private static void ExpandBracesCore(string pattern, List<string> results)
    {
        if (results.Count >= MaxBraceExpansions)
        {
            return;
        }

        if (!TryFindExpandableBraceGroup(pattern, out var openIndex, out var closeIndex, out var commaPositions))
        {
            results.Add(pattern);
            return;
        }

        var prefix = pattern[..openIndex];
        var suffix = pattern[(closeIndex + 1)..];
        var segmentStart = openIndex + 1;

        foreach (var commaIndex in commaPositions)
        {
            ExpandBracesCore(prefix + pattern[segmentStart..commaIndex] + suffix, results);
            if (results.Count >= MaxBraceExpansions)
            {
                return;
            }

            segmentStart = commaIndex + 1;
        }

        ExpandBracesCore(prefix + pattern[segmentStart..closeIndex] + suffix, results);
    }

    private static bool TryFindExpandableBraceGroup(
        string pattern,
        out int openIndex,
        out int closeIndex,
        out List<int> commaPositions)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '{')
            {
                continue;
            }

            var depth = 0;
            List<int>? commas = null;
            for (var j = i + 1; j < pattern.Length; j++)
            {
                var c = pattern[j];
                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    if (depth == 0)
                    {
                        if (commas is not null)
                        {
                            openIndex = i;
                            closeIndex = j;
                            commaPositions = commas;
                            return true;
                        }

                        // Balanced braces with no top-level comma (e.g. "{single}" or "{{a,b}}"):
                        // not directly expandable; continue outer scan for any inner or later group.
                        break;
                    }

                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    commas ??= [];
                    commas.Add(j);
                }
            }
        }

        openIndex = -1;
        closeIndex = -1;
        commaPositions = [];
        return false;
    }

    private static string NormalizeDirectoryPattern(string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.EndsWith('/'))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    private static void CollectPackageManifests(DirectoryInfo directory, string relativePrefix, List<string> manifests)
    {
        if (!directory.Exists)
        {
            return;
        }

        foreach (var child in directory.EnumerateDirectories("*", s_childDirectoryEnumerationOptions))
        {
            var name = child.Name;

            // Prune node_modules and dot-directories before recursing: they never contain
            // workspace members and node_modules in particular can be enormous.
            if (name.Length == 0 || name[0] == '.' || string.Equals(name, "node_modules", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = relativePrefix.Length == 0 ? name : $"{relativePrefix}/{name}";

            if (File.Exists(Path.Combine(child.FullName, PackageJsonFileName)))
            {
                manifests.Add(relative + PackageJsonSuffix);
            }

            // Recurse even into directories that are themselves members: pnpm "packages/**"
            // can match packages nested below another package's directory.
            CollectPackageManifests(child, relative, manifests);
        }
    }
}
