from datetime import timedelta
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import cache
import workflow


class HostedWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.state = self.root / "state"
        self.state.mkdir()
        self.source = self.root / "source"
        cache.git("init", "--quiet", str(self.source))
        (self.source / "source.txt").write_text("Source\n")
        cache.git("add", "--", "source.txt", cwd=self.source)
        self.stamp = "2026-12-09T12:00:00+00:00"
        with patch.dict(os.environ, {"GIT_COMMITTER_DATE": self.stamp, "GIT_AUTHOR_DATE": self.stamp}):
            cache.git("-c", "user.name=Test", "-c", "user.email=test@example.com",
                      "commit", "--quiet", "-m", "Source commit", cwd=self.source)
        self.tip = cache.git("rev-parse", "HEAD", cwd=self.source).stdout.strip()
        cache.git("update-ref", "refs/remotes/origin/main", self.tip, cwd=self.source)
        self.row = {"sha": self.tip, "committed_at": self.stamp}
        self.now = cache.utc("2026-12-09T18:00:00Z")
        self.context = {
            "version": 1, "mode": "daily", "run_now": self.now.isoformat(),
            "source_tip": self.tip,
        }
        self.write_context()
        (self.state / "2026-12-09.jsonl").write_text(json.dumps(self.row) + "\n")
        (self.state / "2026-12-09.md").write_text("# Daily report\n")

    def write_context(self):
        (self.root / "context.json").write_text(json.dumps(self.context))

    def test_validates_daily_index_against_real_pinned_git_history(self):
        self.assertEqual(self.now, workflow.validate(self.root, "daily"))

    def test_missing_commit_is_not_accepted_as_a_verified_empty_day(self):
        (self.state / "2026-12-09.jsonl").write_text("")
        with self.assertRaisesRegex(ValueError, "1 missing"):
            workflow.validate(self.root, "daily")

    def test_duplicate_and_falsified_commit_metadata_fail(self):
        path = self.state / "2026-12-09.jsonl"
        path.write_text((json.dumps(self.row) + "\n") * 2)
        with self.assertRaisesRegex(ValueError, "duplicate SHA"):
            workflow.validate(self.root, "daily")
        self.row["committed_at"] = "2026-12-09T11:00:00Z"
        path.write_text(json.dumps(self.row) + "\n")
        with self.assertRaisesRegex(ValueError, "differs from pinned Git history"):
            workflow.validate(self.root, "daily")

    def test_weekly_requires_seven_complete_days_plus_today(self):
        self.context["mode"] = "weekly"
        self.write_context()
        (self.state / "weekly_2026-12-09.md").write_text("# Weekly report\n")
        with self.assertRaisesRegex(ValueError, "Missing calendar-day index"):
            workflow.validate(self.root, "weekly")
        for offset in range(1, 8):
            day = self.now.date() - timedelta(days=offset)
            (self.state / f"{day}.jsonl").write_text("")
        self.assertEqual(self.now, workflow.validate(self.root, "weekly"))

    def test_missing_report_wrong_mode_and_foreign_snapshot_fail(self):
        with self.assertRaisesRegex(ValueError, "mismatched run context"):
            workflow.validate(self.root, "weekly")
        self.context["source_tip"] = "a" * 40
        self.write_context()
        with self.assertRaisesRegex(ValueError, "not on origin/main"):
            workflow.validate(self.root, "daily")
        self.context["source_tip"] = self.tip
        self.write_context()
        (self.state / "2026-12-09.md").unlink()
        with self.assertRaisesRegex(ValueError, "Missing generated report"):
            workflow.validate(self.root, "daily")

    def test_completion_cli_fails_if_agent_omits_or_fails_cache_save(self):
        for result in ("skipped", "failure", "cancelled", "success"):
            with self.subTest(result=result):
                completed = subprocess.run(
                    [sys.executable, str(Path(workflow.__file__)), "check-completion", "--result", result],
                    text=True, capture_output=True,
                )
                self.assertEqual(result == "success", completed.returncode == 0)
                if result != "success":
                    self.assertIn(f"did not complete: {result}", completed.stderr)


if __name__ == "__main__":
    unittest.main()
