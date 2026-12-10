"""Bounded digest cache with optional, explicitly requested Git branch storage."""

import argparse
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


BRANCH = "memory/commit-digest"
MAX_BYTES = 64 * 1024 * 1024
MAX_FILES = 80
BASELINE = "_store.json"


def git(*args, cwd=None, check=True):
    return subprocess.run(
        ["git", "--no-pager", *args], cwd=cwd, check=check,
        text=True, capture_output=True,
        env={**os.environ, "GIT_TERMINAL_PROMPT": "0"},
    )


def utc(value):
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError("Timestamps must include a UTC offset")
    return parsed.astimezone(timezone.utc)


def cache_date(name):
    # Calendar indexes/reports, weekly reports, and explicit half-open ranges:
    # 2026-12-09.jsonl, weekly_2026-12-09.md,
    # range_20261202T000000Z_20261209T183259Z.md.
    match = re.fullmatch(r"(?:weekly_)?(\d{4}-\d{2}-\d{2})\.(?:md|jsonl)", name)
    if match:
        if name.startswith("weekly_") and not name.endswith(".md"):
            raise ValueError(f"Unexpected cache filename: {name}")
        return datetime.strptime(match[1], "%Y-%m-%d").date()
    match = re.fullmatch(r"range_(\d{8}T\d{6}Z)_(\d{8}T\d{6}Z)\.md", name)
    if match:
        start, end = [datetime.strptime(s, "%Y%m%dT%H%M%SZ") for s in match.groups()]
        if end <= start:
            raise ValueError(f"Invalid report range: {name}")
        return end.date()
    if name == "_repo-knowledge.json":
        return None
    raise ValueError(f"Unexpected cache filename: {name}")


def files(root, strict=True):
    result = []
    for path in root.iterdir():
        if path.name == ".git":
            continue
        if path.name != BASELINE:
            try:
                cache_date(path.name)
            except ValueError:
                if strict:
                    raise
                print(f"Leaving non-cache entry unchanged: {path.name}", file=sys.stderr)
                continue
        if path.is_symlink() or not path.is_file():
            raise ValueError(f"Cache entries must be regular files: {path}")
        if path.name != BASELINE:
            result.append(path)
    return result


def prune(root, now, strict=True):
    cutoff = now.date() - timedelta(days=14)
    retained, expired = [], []
    for path in files(root, strict=strict):
        day = cache_date(path.name)
        if day is not None and day > now.date():
            raise ValueError(f"Future-dated cache entry: {path}")
        if day is not None and day < cutoff:
            expired.append(path)
        else:
            retained.append(path)
    # Validate the retained set before deleting anything. Never evict needed
    # history merely to fit a limit and then call the incomplete cache healthy.
    if len(retained) > MAX_FILES or sum(p.stat().st_size for p in retained) > MAX_BYTES:
        raise ValueError("Retained cache exceeds 80 files or 64 MiB; inspect it before publishing")
    for path in expired:
        path.unlink()
    return retained, len(expired)


def head(remote):
    result = git("ls-remote", "--exit-code", "--heads", remote, f"refs/heads/{BRANCH}", check=False)
    if result.returncode == 2:
        return None
    if result.returncode:
        raise RuntimeError(f"Cannot read memory branch: {result.stderr.strip()}")
    return result.stdout.split()[0]


def restore(root, remote, now):
    if any(root.iterdir()):
        raise ValueError("Restore requires an empty state directory; existing local cache is preserved")
    revision = head(remote)
    if revision:
        with tempfile.TemporaryDirectory(prefix="digest-restore-") as temp:
            checkout = Path(temp) / "memory"
            git("clone", "--depth", "1", "--single-branch", "--branch", BRANCH, remote, str(checkout))
            if git("rev-parse", "HEAD", cwd=checkout).stdout.strip() != revision:
                raise RuntimeError("Memory branch changed during restore; retry in an empty directory")
            retained, _ = prune(checkout, now)
            for path in retained:
                shutil.copyfile(path, root / path.name)
    (root / BASELINE).write_text(json.dumps({"version": 1, "revision": revision}) + "\n")
    return revision


def save(root, remote, now):
    baseline_path = root / BASELINE
    if baseline_path.is_symlink():
        raise ValueError("Memory baseline must not be a symlink")
    baseline = json.loads(baseline_path.read_text())
    if not isinstance(baseline, dict) or baseline.get("version") != 1 or "revision" not in baseline:
        raise ValueError("Invalid memory baseline; restore before saving")
    expected = baseline["revision"]
    revision = head(remote)
    if expected != revision:
        raise RuntimeError("Memory branch changed since restore; restore and regenerate rather than overwrite")
    retained, removed = prune(root, now)
    if not retained:
        raise ValueError("Refusing to publish an empty cache")
    with tempfile.TemporaryDirectory(prefix="digest-save-") as temp:
        checkout = Path(temp) / "memory"
        if revision:
            git("clone", "--depth", "1", "--single-branch", "--branch", BRANCH, remote, str(checkout))
            if git("rev-parse", "HEAD", cwd=checkout).stdout.strip() != expected:
                raise RuntimeError("Memory branch changed during save; restore and regenerate")
            for path in files(checkout):
                path.unlink()
        else:
            git("init", "--quiet", str(checkout))
            git("symbolic-ref", "HEAD", f"refs/heads/{BRANCH}", cwd=checkout)
            git("remote", "add", "origin", remote, cwd=checkout)
        for path in retained:
            shutil.copyfile(path, checkout / path.name)
        names = {p.name for p in retained}
        tracked = git("ls-files", cwd=checkout).stdout.splitlines()
        git("add", "--", *sorted(names | set(tracked)), cwd=checkout)
        changed = git("diff", "--cached", "--quiet", cwd=checkout, check=False)
        if changed.returncode not in (0, 1):
            raise RuntimeError(f"Cannot compare memory changes: {changed.stderr.strip()}")
        if changed.returncode:
            git(
                "-c", "user.name=github-actions[bot]",
                "-c", "user.email=github-actions[bot]@users.noreply.github.com",
                "commit", "--quiet", "-m", "Update bounded commit digest cache", cwd=checkout,
            )
            # Normal push rejects concurrent writers; never force shared memory.
            git("push", "origin", f"HEAD:refs/heads/{BRANCH}", cwd=checkout)
        revision = git("rev-parse", "HEAD", cwd=checkout).stdout.strip()
    baseline_path.write_text(json.dumps({"version": 1, "revision": revision}) + "\n")
    return revision, removed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["prune", "restore", "save"])
    parser.add_argument("--state-dir", required=True, type=Path)
    parser.add_argument("--remote", help="Repository URL/path; uses existing Git credentials")
    parser.add_argument("--now", help="Captured run time, with UTC offset")
    args = parser.parse_args()
    if not args.state_dir.is_absolute() or args.state_dir.is_symlink():
        parser.error("--state-dir must be an absolute, non-symlink directory")
    args.state_dir.mkdir(parents=True, exist_ok=True)
    now = utc(args.now) if args.now else datetime.now(timezone.utc)
    if args.operation == "prune":
        retained, removed = prune(args.state_dir, now, strict=False)
        print(f"Retained {len(retained)} cache files; removed {removed} expired files")
    else:
        if not args.remote:
            parser.error("--remote is required for restore/save")
        if args.operation == "restore":
            print(f"Restored memory revision: {restore(args.state_dir, args.remote, now) or 'new branch'}")
        else:
            revision, removed = save(args.state_dir, args.remote, now)
            print(f"Saved memory revision: {revision}; removed {removed} expired files")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError, OSError, subprocess.CalledProcessError) as error:
        detail = error.stderr.strip() if isinstance(error, subprocess.CalledProcessError) else str(error)
        raise SystemExit(f"Digest cache failed: {detail}") from error
