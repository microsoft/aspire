# Quarantine Tools

Roslyn based utility to add, remove or list `[QuarantinedTest]` and `[ActiveIssue]` attributes on test methods.

- Quarantine: adds `[QuarantinedTest("<issue url>")]` or `[ActiveIssue("<issue url>")]`
- Unquarantine: removes any `QuarantinedTest` or `ActiveIssue` attribute from the method
- List: reports every test method or type that carries a quarantine, disable, skip or outerloop marker

## Prerequisites

- .NET SDK 10+ (for source-file `dotnet run`)

## Preferred usage (dotnet run)

```bash
# Show help
dotnet run --project tools/QuarantineTools -- --help

# Quarantine a test with QuarantinedTest (default mode)
dotnet run --project tools/QuarantineTools -- -q -i https://github.com/microsoft/aspire/issues/1234 Full.Namespace.Type.Method

# Disable a test with ActiveIssue attribute
dotnet run --project tools/QuarantineTools -- -q -m activeissue -i https://github.com/microsoft/aspire/issues/1234 Full.Namespace.Type.Method

# Unquarantine a test with QuarantinedTest (removes attribute)
dotnet run --project tools/QuarantineTools -- -u Full.Namespace.Type.Method

# Re-enable a test with ActiveIssue (removes attribute)
dotnet run --project tools/QuarantineTools -- -u -m activeissue Full.Namespace.Type.Method

# Specify a custom tests root folder (defaults to <repo-root>/tests)
dotnet run --project tools/QuarantineTools -- -q -r tests/MySubset -i https://github.com/org/repo/issues/1 N1.N2.C.M

# Use a custom attribute full name (overrides mode default)
dotnet run --project tools/QuarantineTools -- -q -a MyCompany.Testing.CustomQuarantinedTest -i https://example.com/issue/1 N1.N2.C.M
```

## Listing marked tests

`-l`/`--list` is read-only. It parses the files with Roslyn, so markers in comments or string literals are not
reported and an attribute is always attributed to the method it is applied to, even when it is on a different
line from the method name.

```bash
# One tab-separated line per marker: kind ("?" suffix when conditional), scope, name, issue ("-" if none), file:line
dotnet run --project tools/QuarantineTools -- --list

# JSON for automation
dotnet run --project tools/QuarantineTools -- --list --json

# Scan only changed files. Keep paths with spaces intact and skip deleted files.
(
  set -o pipefail
  git --no-pager diff --name-only -z --diff-filter=d origin/main...HEAD | (
    files=()
    while IFS= read -r -d '' file; do
      files+=("$file")
    done
    if ((${#files[@]})); then
      dotnet run --project tools/QuarantineTools -- --list --json --files "${files[@]}"
    fi
  )
)
```

Each JSON record in `markers` has:

| Field | Value |
|-------|-------|
| `method` | `Namespace.Type.Method`, nested types joined with `+`. This is the form `-q`/`-u` accept. For a type-level marker it is the type name. |
| `file` | Path relative to the repository root, with `/` separators. |
| `line` | 1-based line where the attribute starts. |
| `endLine` | 1-based line where the attribute ends (the same as `line` unless it is wrapped). |
| `kind` | `QuarantinedTest`, `ActiveIssue`, `Skip` or `OuterloopTest`. |
| `issue` | First http(s) URL in the attribute's reason string literal, or `null`. |
| `attribute` | Attribute source text with Roslyn's normalized whitespace, so respacing or reflowing the attribute doesn't change it. |
| `scope` | `method` or `type`. |
| `conditional` | `true` when the marker applies only on some platforms or under a condition: an `ActiveIssue` with arguments after the issue URL, or a `Skip` with `SkipUnless`/`SkipWhen` or an unresolved `?:` condition. |

Rules:

- A method or type with several markers produces one record per marker.
- `Skip` means a `Skip = ...` named argument on any attribute of the method: `[Fact]`, `[Theory]`, derived test attributes, and data rows such as `[InlineData(..., Skip = "...")]`.
- For a type-level marker, `method` is the type name, which `-q`/`-u` do not accept.
- Names use the type that declares the method. A marker on a method of an abstract or generic base class (for example `ConformanceTests<TService, TOptions>` or a `*Base` class) is reported under the base type's name, not the name of each derived test class that appears in test results.
- Assembly-level markers (for example `[assembly: OuterloopTest(...)]`) are not reported.
- Files are parsed without preprocessor symbols, the same way `-q`/`-u` read them: an attribute inside `#if SOME_SYMBOL` is not reported, one inside `#if !SOME_SYMBOL` is.
- Records are sorted by file, then name, line and kind, using ordinal comparison. The `markers` output is the same on every OS and for CRLF or LF checkouts, so the lists from two trees can be compared directly. Error messages can include absolute paths and OS-specific text.
- A missing path, a directory passed to `--files`, or an unreadable or unparseable `.cs` file is listed under `errors` (and on stderr) and makes the exit code `4`. Markers from that file are not reported; markers from other files are.
- `Skip = null` and `Skip = default` are not skips. `Skip = ""` is a skip with no issue URL. For a `?:` value, literal `true` and `false` conditions select the corresponding branch; other conditions are reported as conditional. Symbol values are not resolved.

## Notes on CLI flags

- `-q`/`--quarantine`, `-u`/`--unquarantine` and `-l`/`--list` are mutually exclusive (pick one).
- `--json` and `--files <path>...` apply only to `-l`. `--files` cannot be combined with `-r`; relative paths are resolved against the repository root. `--files` takes every following argument up to the next option, so a test name typed after it is treated as a path and reported as not found.
- `-i`/`--url <issue-url>` is required when using `-q`.
- `-m`/`--mode <mode>` controls which attribute to add/remove:
  - `quarantine` (default): Uses `Aspire.TestUtilities.QuarantinedTest`
  - `activeissue`: Uses `Xunit.ActiveIssueAttribute`
- `-a`/`--attribute <Full.Name>` overrides the default attribute based on mode. The tool accepts name with or without the `Attribute` suffix. If a namespace is supplied, the tool adds a `using` directive when inserting the short attribute name.
- `-r`/`--root <folder>` overrides the scan root (by default, `<repo-root>/tests`). Relative paths are resolved against the repository root, which is the nearest parent folder with a `.git` folder or file (linked worktrees have a `.git` file).
- `-h`/`--help` prints usage information and exits.

## Notes

- Methods are matched by fully-qualified name: `Namespace.Type.Method`. Nested types can use `+`, e.g. `Namespace.Outer+Inner.TestMethod`.
- Attribute matching is syntax-only. An unqualified attribute is matched by its short name without resolving which type it refers to, even when `--attribute` specifies a namespace.
- The tool scans the repo `tests/` folder, ignoring `bin/` and `obj/`. `-q` and `-u` edit files in place.
- Quarantine is idempotent (won't duplicate attributes); unquarantine only removes the attribute if present.
- When using `activeissue` mode, the tool adds `using Xunit;` if needed.
- When using `quarantine` mode (default), the tool adds `using Aspire.TestUtilities;` if needed.
