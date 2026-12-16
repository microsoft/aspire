"""Tests for listing the workflows a person can add as lanes."""

import json
import subprocess
import unittest
from unittest.mock import patch

import workflows


def _run(workflow_id, event, branch, created, conclusion="success"):
    return {"workflow_id": workflow_id, "event": event, "head_branch": branch, "created_at": created,
            "conclusion": conclusion, "html_url": f"https://github.test/runs/{workflow_id}-{created}"}


class SummarizeTests(unittest.TestCase):
    def test_lists_push_and_schedule_workflows_on_delivery_branches(self):
        catalog = [
            {"id": 1, "name": "CI", "path": ".github/workflows/ci.yml", "state": "active"},
            {"id": 2, "name": "Nightly", "path": ".github/workflows/nightly.yml", "state": "active"},
            {"id": 3, "name": "Docs", "path": ".github/workflows/docs.yml", "state": "disabled_manually"},
            {"id": 4, "name": "PR only", "path": ".github/workflows/pr.yml", "state": "active"},
        ]
        runs = [  # newest first, as the API lists them
            _run(2, "schedule", "main", "2026-12-14T06:00:00Z", "failure"),
            _run(1, "push", "release/1.0", "2026-12-13T10:00:00Z"),
            _run(1, "push", "ankj/topic", "2026-12-13T09:00:00Z", "failure"),
            _run(2, "schedule", "main", "2026-12-13T06:00:00Z"),
            _run(1, "push", "main", "2026-12-12T10:00:00Z"),
            _run(3, "push", "main", "2026-12-01T10:00:00Z"),
            _run(4, "pull_request", "feature", "2026-12-12T10:00:00Z"),
        ]

        rows = workflows.summarize(catalog, runs, "main", {"ci.yml": ["github-ci-main"]})

        self.assertEqual([(row["workflow"], row["events"], row["branches"], row["last_conclusion"], row["tracked"])
                          for row in rows], [
            ("nightly.yml", {"schedule": 2}, ["main"], "failure", []),
            ("docs.yml", {"push": 1}, ["main"], "success", []),
            ("ci.yml", {"push": 2}, ["main", "release/1.0"], "success", ["github-ci-main"]),
        ])
        self.assertEqual(rows[1]["state"], "disabled_manually")


class CollectTests(unittest.TestCase):
    def runner(self, responses):
        def run(command, **kwargs):
            path = command[-1]
            body = next(value for key, value in responses.items() if key in path)
            return subprocess.CompletedProcess(command, 0, json.dumps(body(path) if callable(body) else body), "")
        return run

    def test_a_day_missing_runs_fails_instead_of_undercounting(self):
        runner = self.runner({
            "actions/workflows": [{"workflows": []}],
            "actions/runs": lambda path: [{"total_count": 1500, "workflow_runs": [{"id": 1}]}],
            "/repos/o/r": [{"default_branch": "main"}],
        })

        with patch.object(workflows.health.time, "sleep"), patch("sys.stderr"), \
                self.assertRaisesRegex(ValueError, "listed 1 of 1500"):
            workflows.collect("o/r", 1, runner=runner)

    def test_inconsistent_pages_retry_instead_of_counting_a_duplicate_run(self):
        replies = iter([
            [{"total_count": 3, "workflow_runs": [{"id": 1}, {"id": 2}]},
             {"total_count": 3, "workflow_runs": [{"id": 2}]}],
            [{"total_count": 3, "workflow_runs": [{"id": 1}, {"id": 2}]},
             {"total_count": 3, "workflow_runs": [{"id": 3}]}],
        ])
        runner = self.runner({"actions/runs": lambda _: next(replies)})

        with patch.object(workflows.health.time, "sleep") as sleep:
            runs = workflows._runs_for_day("o/r", "push", "2026-12-14", runner)

        self.assertEqual([run["id"] for run in runs], [1, 2, 3])
        sleep.assert_called_once()

    def test_workflow_listing_retries_network_errors_and_malformed_successes(self):
        replies = iter([(1, "", "HTTP 503"), (0, "<not JSON>", ""), (0, "{}", ""),
                        (0, '[{"default_branch":"main"}]', "")])

        def runner(command, **kwargs):
            return subprocess.CompletedProcess(command, *next(replies))

        with patch.object(workflows.health.time, "sleep") as sleep:
            result = workflows._gh_json("/repos/o/r", runner, lambda page: "default_branch" in page)

        self.assertEqual(result, [{"default_branch": "main"}])
        self.assertEqual(sleep.call_count, 3)
