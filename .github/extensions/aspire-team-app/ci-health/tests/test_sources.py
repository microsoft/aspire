import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import ci_health as health
import run
import sources


class SourceTests(unittest.TestCase):
    NOW = "2026-12-14T12:00:00Z"

    def setUp(self):
        self.config = sources.load_config(health.rolling_prompt_path())

    def test_aspire_collection_preserves_legacy_lanes_and_cache_keys(self):
        legacy = sources.load_config(Path(__file__).with_name("testdata") / "aspire-resolved-lanes.json")
        github = ["release/13.4", "release/17.0"]
        azure = ["release/17.0"]
        start = health._rolling_dates(self.NOW, health._rolling_source_retention_days(legacy))[0]
        expected = health.resolve_rolling_config(legacy, {"status": "complete", "start": start, "through": self.NOW,
                                                         sources.GITHUB: github, sources.AZURE: azure}, self.NOW)
        resolved = sources.compile_config(self.config, {"github-ci": github, "azdo-internal": azure})

        self.assertEqual(run._identity(resolved), run._identity(expected))
        self.assertEqual(health._rolling_source_state_identity(resolved), health._rolling_source_state_identity(expected))
        self.assertEqual([{key: value for key, value in lane.items() if key != "critical"}
                          for lane in resolved["lanes"]], expected["lanes"])
        self.assertEqual([lane["id"] for lane in resolved["lanes"] if not lane["critical"]],
                         ["github-daily-smoke-main"])

    def test_pinned_release_and_discovery_share_a_lane_and_presentation_can_change(self):
        original = sources.compile_config(self.config, {"github-ci": ["release/17.0"]})
        source = self.config["sources"][0]
        source.update(label="Delivery", critical=False, branches=["main", "release/*", "release/17.0"])
        changed = sources.compile_config(self.config, {"github-ci": ["release/17.0"]})

        self.assertEqual(run._identity(changed), run._identity(original))
        self.assertEqual(health._rolling_lane_identity(changed), health._rolling_lane_identity(original))
        release, = [lane for lane in changed["lanes"] if lane["branch"] == "release/17.0"]
        self.assertEqual((release["label"], release["critical"]), ("Delivery — release/17.0", False))

    def test_discovered_and_pinned_populations_from_different_sources_cannot_overlap(self):
        self.config["sources"].append({**self.config["sources"][0], "id": "manual", "branches": ["release/17.0"]})
        sources.compile_config(self.config)
        with self.assertRaisesRegex(ValueError, "overlapping CI populations: github-ci-release-.*manual-release-"):
            sources.compile_config(self.config, {"github-ci": ["release/17.0"]})

    def test_azure_populations_overlap_only_with_shared_eligible_reasons(self):
        pipeline = self.config["sources"][-2]
        other = {**pipeline, "id": "manual", "branches": ["main"], "eligible_reasons": ["manual"]}
        self.config["sources"].append(other)
        sources.compile_config(self.config)
        other["eligible_reasons"].append("batchedCI")
        with self.assertRaisesRegex(ValueError, "azdo-internal-main and manual-main.*batchedCI"):
            sources.compile_config(self.config)

    def test_invalid_fields_and_role_references_are_rejected(self):
        for field, value, error in (
            ("workflo", "ci.yml", "unsupported fields: workflo"),
            ("definition_id", 1602, "unsupported fields: definition_id"),
        ):
            with self.subTest(field=field):
                source = self.config["sources"][0]
                with patch.dict(source, {field: value}), self.assertRaisesRegex(ValueError, error):
                    sources.compile_config(self.config)
        with patch.dict(self.config["primary_lane"], {"branch": "release/17.0"}):
            with self.assertRaisesRegex(ValueError, "primary_lane must reference a declared literal branch"):
                sources.compile_config(self.config)
        self.config["sources"].append(self.config["sources"][0])
        with self.assertRaisesRegex(ValueError, "duplicate source id"):
            sources.compile_config(self.config)

    def test_distinct_literal_branches_with_colliding_lane_ids_are_rejected(self):
        self.config["sources"][0]["branches"].extend(["release/17.0", "release/18.0"])
        with patch.object(sources.hashlib, "sha256", return_value=sources.hashlib.sha256()):
            with self.assertRaisesRegex(ValueError, "generated CI lane IDs collide"):
                sources.compile_config(self.config)

    def test_each_source_discovers_its_own_eligible_releases(self):
        self.config["sources"][1]["branches"].append("release/*")

        def runner(command, **kwargs):
            if command[0] == "az":
                builds = [{"id": index, "sourceBranch": f"refs/heads/release/{index}.0", "reason": reason,
                           "queueTime": "2026-12-14T09:00:00Z",
                           "definition": {"id": 1602, "name": "microsoft-aspire"}}
                          for index, reason in enumerate(("individualCI", "manual"), 19)]
                return subprocess.CompletedProcess(command, 0, json.dumps({"count": len(builds), "value": builds}), "")
            endpoint = next(arg for arg in command if "/actions/workflows/" in arg)
            branch, event = ("release/17.0", "push") if "/ci.yml/" in endpoint else ("release/18.0", "schedule")
            records = [{"id": index, "head_branch": name, "event": event,
                        "status": "queued", "created_at": "2026-12-14T09:00:00Z"}
                       for index, name in enumerate((branch, "release/smoke/topic"), 10)]
            return subprocess.CompletedProcess(command, 0, json.dumps([{
                "total_count": len(records), "workflow_runs": records,
            }]), "")

        with TemporaryDirectory(dir=".") as directory:
            found, coverage = sources.discover(self.config, self.NOW, directory, command_runner=runner)
            compiled = sources.compile_config(self.config, found)
            self.assertEqual(sorted(Path(directory).glob("*/collection-checkpoint.json")),
                             [Path(directory) / source / "collection-checkpoint.json"
                              for source in ("azdo-internal", "github-ci", "github-outerloop")])

        self.assertEqual(coverage[sources.GITHUB], ["release/17.0", "release/18.0"])
        self.assertEqual(coverage[sources.AZURE], ["release/19.0"])
        self.assertEqual([lane["label"] for lane in compiled["lanes"][-3:]],
                         ["GitHub CI — release/17.0", "GitHub outerloop — release/18.0",
                          "AzDO internal — release/19.0"])

    def test_discovery_failure_is_unavailable_not_a_complete_empty_population(self):
        def runner(command, **kwargs):
            return subprocess.CompletedProcess(command, 1, "", "HTTP 404: workflow not found")

        with TemporaryDirectory(dir=".") as directory, patch("sys.stderr"):
            with self.assertRaisesRegex(ValueError, "release coverage unavailable for github-ci"):
                sources.discover(self.config, self.NOW, directory, command_runner=runner)
            receipt = json.loads((Path(directory) / "coverage.json").read_text())

        self.assertEqual(receipt["status"], "unavailable")
        self.assertEqual(receipt["source"], "github-ci")

    def test_discovery_keeps_idle_release_branches_within_configured_retention(self):
        self.config["history_retention_days"] = 45
        first = health._rolling_dates(self.NOW, 45)[0]
        idle = health._rolling_dates(self.NOW, 31)[0] + "T09:00:00Z"
        github_ranges = []

        def runner(command, **kwargs):
            if command[0] == "az":
                builds = [{"id": 1, "sourceBranch": "refs/heads/release/17.0", "reason": "individualCI",
                           "queueTime": idle, "definition": {"id": 1602, "name": "microsoft-aspire"}}] if any(
                               arg.startswith("minTime=") and arg.removeprefix("minTime=") <= idle for arg in command
                           ) else []
                return subprocess.CompletedProcess(command, 0, json.dumps({"count": len(builds), "value": builds}), "")
            start, end = next(arg.removeprefix("created=").split("..") for arg in command if arg.startswith("created="))
            github_ranges.append((start[:10], end[:10]))
            if start[:10] == first and end[:10] != first:
                pages = [{"total_count": count, "workflow_runs": []} for count in (1221, 1000)]
                return subprocess.CompletedProcess(command, 0, json.dumps(pages), "")
            runs = [{"id": 2, "head_branch": "release/17.0", "event": "push", "status": "completed",
                     "created_at": idle}] if start <= idle <= end else []
            return subprocess.CompletedProcess(command, 0, json.dumps([{
                "total_count": len(runs), "workflow_runs": runs,
            }]), "")

        with TemporaryDirectory(dir=".") as directory:
            _, coverage = sources.discover(self.config, self.NOW, directory, command_runner=runner)

        self.assertEqual(coverage["start"], first)
        self.assertIn((idle[:10], idle[:10]), github_ranges)
        self.assertEqual(coverage[sources.GITHUB], ["release/17.0"])
        self.assertEqual(coverage[sources.AZURE], ["release/17.0"])
