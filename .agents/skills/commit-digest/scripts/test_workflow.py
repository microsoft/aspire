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
        self.temp = tempfile.TemporaryDirectory(dir=Path(__file__).parent)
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
            "closed_issues": {
                "query": workflow.closed_issue_query("daily", self.now),
                "count": 325, "source": "GitHub GraphQL search.issueCount",
            },
        }
        self.write_context()
        (self.state / "2026-12-09.jsonl").write_text(json.dumps(self.row) + "\n")
        self.report = (
            "# Daily report\n\n| Metric | Result |\n|---|---|\n"
            "| ✅ Currently closed issues — GitHub search | **325** |\n"
        )
        (self.state / "2026-12-09.md").write_text(self.report)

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
        self.context["closed_issues"]["query"] = workflow.closed_issue_query("weekly", self.now)
        self.write_context()
        (self.state / "weekly_2026-12-09.md").write_text(self.report)
        with self.assertRaisesRegex(ValueError, "Missing calendar-day index"):
            workflow.validate(self.root, "weekly")
        for offset in range(1, 8):
            day = self.now.date() - timedelta(days=offset)
            (self.state / f"{day}.jsonl").write_text("")
        self.assertEqual(self.now, workflow.validate(self.root, "weekly"))

    def test_captures_body_free_aggregate_for_exact_utc_search_window(self):
        now = cache.utc("2026-12-10T02:03:19Z")
        for mode, start in (("daily", "2026-12-10"), ("weekly", "2026-12-03")):
            with self.subTest(mode=mode), patch.object(subprocess, "run") as run:
                run.return_value.stdout = '{"data":{"search":{"issueCount":325}}}'
                aggregate = workflow.capture_closed_issues(mode, now)
                query = (
                    "repo:microsoft/aspire is:issue is:closed "
                    f"closed:{start}T00:00:00Z..2026-12-10T02:03:18Z"
                )
                self.assertEqual({
                    "query": query, "count": 325, "source": "GitHub GraphQL search.issueCount",
                }, aggregate)
                self.assertEqual(["gh", "api", "graphql", "--input", "-"], run.call_args.args[0])
                self.assertEqual({
                    "query": (
                        "query($query: String!) { search(query: $query, type: ISSUE, first: 1) { issueCount } }"
                    ),
                    "variables": {"query": query},
                }, json.loads(run.call_args.kwargs["input"]))

    def test_preparation_persists_aggregate_with_the_captured_cutoff(self):
        run_dir = self.root / "prepared"
        environment = self.root / "github-env"
        aggregate = self.context["closed_issues"]
        cache.git("branch", "-M", "main", cwd=self.source)
        with (
            patch.dict(os.environ, {"GITHUB_REPOSITORY": "example/workflows", "GITHUB_ENV": str(environment)}),
            patch.object(workflow, "SOURCE", str(self.source)),
            patch.object(cache, "restore", return_value=None),
            patch.object(workflow, "datetime") as clock,
            patch.object(workflow, "capture_closed_issues", return_value=aggregate) as capture,
        ):
            clock.now.return_value = self.now
            workflow.prepare(run_dir, "daily")
        context = json.loads((run_dir / "context.json").read_text())
        self.assertEqual(self.now.isoformat(), context["run_now"])
        self.assertEqual(aggregate, context["closed_issues"])
        capture.assert_called_once_with("daily", self.now)

    def test_daily_midnight_has_zero_width_window_without_api_request(self):
        with patch.object(subprocess, "run") as run:
            self.assertEqual(
                {"query": None, "count": 0, "source": "empty UTC window"},
                workflow.capture_closed_issues("daily", cache.utc("2026-12-10T00:00:00Z")),
            )
        run.assert_not_called()

    def test_malformed_and_failed_aggregate_requests_fail_instead_of_reporting_zero(self):
        payloads = (
            "", "null", "[]", "{}", '{"data":{"search":null}}',
            '{"data":{"search":{"issueCount":-1}}}',
            '{"data":{"search":{"issueCount":"325"}}}',
            '{"data":{"search":{"issueCount":true}}}',
            '{"data":{"search":{"issueCount":0}},"errors":[{"message":"Denied"}]}',
        )
        for payload in payloads:
            with self.subTest(payload=payload), patch.object(subprocess, "run") as run:
                run.return_value.stdout = payload
                with self.assertRaisesRegex(ValueError, "Invalid closed-issue aggregate response"):
                    workflow.capture_closed_issues("daily", self.now)
        with patch.object(subprocess, "run", side_effect=subprocess.CalledProcessError(
            1, ["gh"], stderr="HTTP 403: rate limit exceeded",
        )):
            with self.assertRaisesRegex(RuntimeError, "aggregate query failed: HTTP 403"):
                workflow.capture_closed_issues("daily", self.now)
        with patch.object(subprocess, "run", side_effect=subprocess.TimeoutExpired(["gh"], 60)):
            with self.assertRaisesRegex(RuntimeError, "aggregate query timed out"):
                workflow.capture_closed_issues("daily", self.now)

    def test_report_rejects_accessible_issue_subtotal_and_partial_aggregate(self):
        for result in ("**123** observed (partial)", "**325** observed (partial)", "**324**", "unavailable"):
            with self.subTest(result=result):
                (self.state / "2026-12-09.md").write_text(self.report.replace("**325**", result))
                with self.assertRaisesRegex(ValueError, "must match captured search aggregate"):
                    workflow.validate(self.root, "daily")

    def test_report_requires_valid_captured_aggregate_provenance(self):
        original = self.context["closed_issues"]
        for aggregate in (
            None, {**original, "count": -1}, {**original, "count": "325"},
            {**original, "query": "repo:example/other"}, {**original, "source": "visible issue items"},
        ):
            with self.subTest(aggregate=aggregate):
                self.context["closed_issues"] = aggregate
                self.write_context()
                with self.assertRaisesRegex(ValueError, "Invalid or missing captured closed-issue aggregate"):
                    workflow.validate(self.root, "daily")

    def test_report_rejects_copied_assessment_but_accepts_substantive_description(self):
        path = self.state / "2026-12-09.md"
        path.write_text(self.report + (
            "\n- **.NET CLI tool APIs** — [#22189](https://github.com/microsoft/aspire/pull/22189)\n\n"
            "  Self-reported assessment, not an independent review.\n"
            "  Assessed revision: `7fa08f85794c7d136d744b755b491511d7e82de8` / Dimension / Assessment / Rationale /\n"
        ))
        with self.assertRaisesRegex(ValueError, "copied PR assessment boilerplate"):
            workflow.validate(self.root, "daily")
        path.write_text(self.report + "\nCanonical .NET CLI tool APIs let AppHosts model local tools.\n")
        self.assertEqual(self.now, workflow.validate(self.root, "daily"))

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
