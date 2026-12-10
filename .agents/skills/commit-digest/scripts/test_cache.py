from datetime import datetime, timezone
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import cache


NOW = datetime(2026, 12, 9, 18, 30, tzinfo=timezone.utc)


class CacheTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.remote = str(self.root / "remote.git")
        cache.git("init", "--bare", "--quiet", self.remote)
        self.state = self.root / "state"
        self.state.mkdir()

    def test_roundtrip_replaces_reports_and_removes_expired_remote_files(self):
        self.assertIsNone(cache.restore(self.state, self.remote, NOW))
        (self.state / "2026-11-25.jsonl").write_text('{"pr":1}\n')
        (self.state / "2026-12-09.md").write_text("First report\n")
        first, _ = cache.save(self.state, self.remote, NOW)
        reader = self.root / "reader"
        reader.mkdir()
        self.assertEqual(first, cache.restore(reader, self.remote, NOW))
        self.assertEqual("First report\n", (reader / "2026-12-09.md").read_text())

        later = datetime(2026, 12, 10, 0, 0, tzinfo=timezone.utc)
        (reader / "2026-12-09.md").write_text("Revised report\n")
        second, removed = cache.save(reader, self.remote, later)
        self.assertNotEqual(first, second)
        self.assertEqual(1, removed)
        listed = cache.git("--git-dir", self.remote, "ls-tree", "--name-only", second).stdout.splitlines()
        self.assertEqual(["2026-12-09.md"], listed)
        branches = cache.git("--git-dir", self.remote, "for-each-ref", "--format=%(refname)").stdout.splitlines()
        self.assertEqual(["refs/heads/memory/commit-digest"], branches)
        unchanged, _ = cache.save(reader, self.remote, later)
        self.assertEqual(second, unchanged)

    def test_stale_writer_cannot_erase_another_runs_cache(self):
        cache.restore(self.state, self.remote, NOW)
        other = self.root / "other"
        other.mkdir()
        cache.restore(other, self.remote, NOW)
        (self.state / "2026-12-09.md").write_text("Winning run\n")
        revision, _ = cache.save(self.state, self.remote, NOW)
        (other / "weekly_2026-12-09.md").write_text("Stale run\n")
        with self.assertRaisesRegex(RuntimeError, "changed since restore"):
            cache.save(other, self.remote, NOW)
        self.assertEqual(revision, cache.head(self.remote))

    def test_existing_source_branch_is_unchanged(self):
        source = self.root / "source"
        cache.git("init", "--quiet", str(source))
        (source / "source.txt").write_text("Source, not cache\n")
        cache.git("add", "--", "source.txt", cwd=source)
        cache.git("-c", "user.name=Test", "-c", "user.email=test@example.com",
                  "commit", "--quiet", "-m", "Seed source", cwd=source)
        original = cache.git("rev-parse", "HEAD", cwd=source).stdout.strip()
        cache.git("push", self.remote, "HEAD:refs/heads/main", cwd=source)
        cache.restore(self.state, self.remote, NOW)
        (self.state / "2026-12-09.md").write_text("Digest\n")
        cache.save(self.state, self.remote, NOW)
        current = cache.git("--git-dir", self.remote, "rev-parse", "refs/heads/main").stdout.strip()
        self.assertEqual(original, current)
        content = cache.git("--git-dir", self.remote, "show", "main:source.txt").stdout
        self.assertEqual("Source, not cache\n", content)

    def test_pruning_keeps_fourteen_previous_days_and_expires_custom_ranges(self):
        names = [
            "2026-11-24.jsonl", "2026-11-25.jsonl", "2026-12-09.md",
            "weekly_2026-11-24.md",
            "range_20261120T000000Z_20261124T120000Z.md",
            "range_20261120T000000Z_20261126T120000Z.md",
            "_repo-knowledge.json",
        ]
        for name in names:
            (self.state / name).write_text("{}")
        kept, removed = cache.prune(self.state, NOW)
        self.assertEqual(3, removed)
        self.assertEqual(
            {"2026-11-25.jsonl", "2026-12-09.md", "_repo-knowledge.json",
             "range_20261120T000000Z_20261126T120000Z.md"},
            {p.name for p in kept},
        )

    def test_unknown_files_and_symlinks_are_not_published_or_deleted(self):
        cache.restore(self.state, self.remote, NOW)
        old = self.state / "2026-11-01.md"
        old.write_text("Old\n")
        unknown = self.state / "credentials.json"
        unknown.write_text("Not digest data\n")
        with self.assertRaisesRegex(ValueError, "Unexpected cache filename"):
            cache.save(self.state, self.remote, NOW)
        self.assertTrue(old.exists())
        self.assertIsNone(cache.head(self.remote))
        unknown.unlink()
        outside = self.root / "outside.md"
        outside.write_text("Outside\n")
        (self.state / "2026-12-09.md").symlink_to(outside)
        with self.assertRaisesRegex(ValueError, "regular files"):
            cache.save(self.state, self.remote, NOW)
        self.assertEqual("Outside\n", outside.read_text())

    def test_size_budget_fails_instead_of_eviction_of_needed_history(self):
        path = self.state / "2026-12-09.jsonl"
        path.write_text('{"pr":123456789}\n')
        with patch.object(cache, "MAX_BYTES", 4):
            with self.assertRaisesRegex(ValueError, "exceeds"):
                cache.prune(self.state, NOW)
        self.assertTrue(path.exists())

    def test_local_prune_leaves_existing_non_cache_notes_untouched(self):
        note = self.state / "repo-pulse-themes-and-categories.md"
        note.write_text("Personal note\n")
        (self.state / "2026-11-24.jsonl").write_text("{}\n")
        kept, removed = cache.prune(self.state, NOW, strict=False)
        self.assertEqual([], kept)
        self.assertEqual(1, removed)
        self.assertEqual("Personal note\n", note.read_text())
        with self.assertRaisesRegex(ValueError, "Unexpected cache filename"):
            cache.prune(self.state, NOW)

    def test_restore_preserves_existing_local_data_and_surfaces_transport_failure(self):
        report = self.state / "2026-12-09.md"
        report.write_text("Keep\n")
        with self.assertRaisesRegex(ValueError, "empty state directory"):
            cache.restore(self.state, self.remote, NOW)
        self.assertEqual("Keep\n", report.read_text())
        empty = self.root / "empty"
        empty.mkdir()
        with self.assertRaisesRegex(RuntimeError, "Cannot read memory branch"):
            cache.restore(empty, str(self.root / "missing.git"), NOW)
        self.assertEqual([], list(empty.iterdir()))

    def test_save_requires_restore_and_rejects_bad_dates(self):
        with self.assertRaises(FileNotFoundError):
            cache.save(self.state, self.remote, NOW)
        for name in ("weekly_2026-12-09.jsonl", "2026-13-09.md",
                     "range_20261209T000000Z_20261208T000000Z.md"):
            with self.subTest(name=name), self.assertRaises(ValueError):
                cache.cache_date(name)
        (self.state / "2026-12-10.md").write_text("Future\n")
        with self.assertRaisesRegex(ValueError, "Future-dated"):
            cache.prune(self.state, NOW)


if __name__ == "__main__":
    unittest.main()
