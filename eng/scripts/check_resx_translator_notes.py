"""Check translator notes on added or changed neutral RESX strings."""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET


RESX_PATHSPEC = ":(glob)src/**/*.resx"

# Match .NET composite format items such as {0,-8:N2}. Consume escaped opening
# braces first: {{0}} is literal, while {{{1:D}}} contains an item for index 1.
# https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
FORMAT_ITEM = re.compile(r"\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}")


def git(workspace: Path, *args: str) -> bytes:
    return subprocess.check_output(["git", *args], cwd=workspace)


def git_fields(workspace: Path, *args: str) -> list[str]:
    return [os.fsdecode(field) for field in git(workspace, *args).split(b"\0")[:-1]]


def changed_paths(workspace: Path, base: str, head: str | None) -> dict[str, str | None]:
    revisions = [base, head] if head is not None else [base]
    fields = iter(git_fields(
        workspace, "diff", "--name-status", "-z", "--find-renames", "--diff-filter=AMR",
        *revisions, "--", RESX_PATHSPEC,
    ))
    changes: dict[str, str | None] = {}
    # --name-status -z emits M\0path\0, or R100\0old-path\0new-path\0 for a rename.
    for status in fields:
        path = next(fields)
        if status.startswith("R"):
            changes[next(fields)] = path
        else:
            changes[path] = None if status == "A" else path
    if head is None:
        for path in git_fields(workspace, "ls-files", "-z", "--others", "--exclude-standard", "--", RESX_PATHSPEC):
            changes.setdefault(path, None)
    return changes


def read_entries(path: str, contents: bytes) -> dict[str, tuple[str, str]]:
    try:
        root = ET.fromstring(contents)
    except (ET.ParseError, LookupError) as error:
        raise ValueError(f"{path}: {error}") from error
    if root.tag != "root":
        raise ValueError(f"{path}: expected a RESX <root> element")

    entries: dict[str, tuple[str, str]] = {}
    for entry in root.findall("data"):
        resource_type = entry.attrib.get("type", "System.String").split(",", 1)[0]
        if resource_type != "System.String" or "mimetype" in entry.attrib:
            continue
        key = entry.get("name")
        if not key:
            raise ValueError(f"{path}: found a <data> entry without a name")
        value = entry.findtext("value")
        if value is None or key in entries:
            raise ValueError(f"{path}:{key}: expected one string entry with a <value>")
        entries[key] = value, entry.findtext("comment", "").strip()
    return entries


def placeholder_indices(text: str) -> set[str]:
    return {index.lstrip("0") or "0" for index in FORMAT_ITEM.findall(text) if index}


def check(workspace: Path, base: str, head: str | None) -> list[str]:
    paths = changed_paths(workspace, base, head)
    if not paths:
        return []

    head_paths = set(git_fields(workspace, "ls-tree", "-rz", "--name-only", head, "--", "src")) if head else None
    findings = []
    for path, old_path in sorted(paths.items()):
        # The shared Directory.Build.targets uses designer pairs to identify neutral
        # RESX. This also supports dotted names without guessing locale suffixes.
        designer = Path(path).with_suffix(".Designer.cs").as_posix()
        if not (designer in head_paths if head_paths is not None else (workspace / designer).is_file()):
            continue

        current_bytes = git(workspace, "cat-file", "blob", f"{head}:{path}") if head else (workspace / path).read_bytes()
        previous = read_entries(old_path, git(workspace, "cat-file", "blob", f"{base}:{old_path}")) if old_path else {}
        for key, (value, note) in read_entries(path, current_bytes).items():
            # Compare decoded values verbatim: whitespace inside <value> can be visible.
            if key in previous and previous[key][0] == value:
                continue
            if not note:
                findings.append(f"{path}:{key}: missing translator context; add a non-empty <comment>.")
                continue
            missing = placeholder_indices(value) - placeholder_indices(note)
            if missing:
                placeholders = ", ".join(f"{{{index}}}" for index in sorted(missing, key=lambda index: (len(index), index)))
                findings.append(f"{path}:{key}: translator note does not mention {placeholders}.")
    return findings


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True, help="Base commit (use the merge base for PR changes).")
    parser.add_argument("--head", help="Head commit to check (defaults to the working tree).")
    args = parser.parse_args()

    try:
        workspace = Path(os.fsdecode(git(Path.cwd(), "rev-parse", "--show-toplevel").rstrip(b"\r\n")))
        base = git(workspace, "rev-parse", "--verify", "--end-of-options", f"{args.base}^{{commit}}").decode().strip()
        head = (
            git(workspace, "rev-parse", "--verify", "--end-of-options", f"{args.head}^{{commit}}").decode().strip()
            if args.head is not None else None
        )
        findings = check(workspace, base, head)
    except (OSError, subprocess.CalledProcessError, ValueError) as error:
        print(f"RESX translator note check could not run: {error}", file=sys.stderr)
        return 2

    for finding in findings:
        print(finding, file=sys.stderr)
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
