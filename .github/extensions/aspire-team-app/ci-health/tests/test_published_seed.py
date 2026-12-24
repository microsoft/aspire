import copy
import gzip
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
import zipfile

import ci_health as health
import published_seed as seed
import rolling_pages as pages
import run
import sources
from shared_json_store import SharedJsonStore, StoreConflict, _digest, _encoded


def _wire(seed_content):
    return _encoded({**seed_content, "sha256": _digest(seed_content)}) + b"\n"


def _encode(config, cutoff, state):
    """Build small GitHub-only cases; the mixed gzip is produced independently."""
    identity = seed.identity(config)
    source_id = "github:" + identity["repository"]
    pr = identity["source"]["pr_ci"]
    pr_id = pr["id"]
    pr["source_id"] = source_id
    lanes = [{**lane, "source_id": source_id} for lane in state["identity"]["lanes"] if lane["provider"] == sources.GITHUB]
    ids = {lane["id"] for lane in lanes}
    records = []
    pr_records = []
    attempts = {}
    for row in (*state["records"], *state["pr_ci_records"]):
        if row["lane_id"] not in ids | {pr_id}:
            continue
        id_ = f"{source_id}:{row['id']}"
        wire_row = {**row, "source": sources.GITHUB, "source_id": source_id, "identity": id_,
                    "url": f"https://github.com/{identity['repository']}/actions/runs/{row['id']}",
                    "raw_reason": row["event"], "raw_result": row["final_conclusion"],
                    "rerun_actor": None}
        (pr_records if row["lane_id"] == pr_id else records).append(wire_row)
        key = health._rolling_test_evidence_cache_key(row)
        if key in state["evidence"]["attempts"]:
            item = state["evidence"]["attempts"][key]
            attempts[f"{id_}:{row['initial_attempt']}"] = {
                **{field: value for field, value in item.items() if field != "artifact_name"}, "identity": id_}
    coverage = {lane_id: {"last_full_reconciliation": state["last_full_reconciliation"],
                          "date_observed_at": {day: state["date_observed_at"].get(day) or cutoff for day in
                                               state["pr_ci_complete_dates" if lane_id == pr_id else "complete_dates"]}}
                for lane_id in ids | {pr_id}}
    return _wire({"schema_version": 3, "identity": identity, "collected_at": cutoff,
                  "state": {"schema_version": 6, "identity": {**identity["source"], "lanes": lanes},
                            "coverage": coverage, "release_discovery": {}, "records": records,
                            "pr_ci_records": pr_records, "evidence": {
                                **health._rolling_test_evidence_cache(attempts), "schema_version": 3}}})


class PublishedSeedTests(unittest.TestCase):
    NOW = "2026-12-14T17:00:00Z"
    OLDER = "2026-12-14T14:00:00Z"
    ACTIONS = {"GITHUB_ACTIONS": "true", "GITHUB_REPOSITORY": "microsoft/aspire",
               "GITHUB_REF": "refs/heads/main", "GITHUB_EVENT_NAME": "schedule"}

    def setUp(self):
        self.raw_config = sources.load_config(health.rolling_prompt_path())
        self.config = sources.compile_config(self.raw_config)
        self.now = health._parse(self.NOW)
        self.github = "github-ci-main"
        self.azure = "azdo-internal-main"
        self.pr = self.config["pr_ci"]["id"]
        self.dates = health._rolling_dates(self.NOW, 90)
        created = f"{self.dates[10]}T12:00:00Z"

        def record(lane, provider, number):
            return {"lane_id": lane, "source": provider, "id": number,
                    "identity": f"{provider}:{number}", "created_at": created,
                    "workflow": "ci.yml", "event": "pull_request" if lane == self.pr else "push",
                    "branch": "dnceng/public-fix" if lane == self.pr else "main",
                    "initial_attempt": 1, "latest_attempt": 1, "final_status": "completed",
                    "counted": True, "initial_conclusion": "failure", "final_conclusion": "failure",
                    "initial_started_at": created, "initial_completed_at": created}

        delivery = {**record(self.github, "github", 1), "rerun_actor": "dnceng"}
        self.state = {
            "schema_version": health.ROLLING_SOURCE_STATE_SCHEMA_VERSION,
            "identity": health._rolling_source_state_identity(self.config),
            "last_full_reconciliation": self.dates[-2],
            "date_observed_at": {day: self.OLDER for day in self.dates},
            "complete_dates": self.dates.copy(),
            "pr_ci_complete_dates": self.dates.copy(),
            "records": [delivery, {
                **record(self.azure, "azure-devops", 2), "provider_result": "succeeded",
                "build_url": "https://dev.azure.com/dnceng/internal/_build/results?buildId=2",
            }],
            "pr_ci_records": [record(self.pr, "github", 3)],
            "evidence": health._rolling_test_evidence_cache({
                "github:1:1": {
                    **{key: delivery[key] for key in ("identity", "lane_id", "created_at",
                                                     "initial_attempt", "initial_started_at", "initial_completed_at")},
                    "run_id": 1, "observed_at": self.OLDER, "retry_count": 1,
                    "artifact_identity": f"sha256:{'a' * 64}",
                    "parser_version": health.ROLLING_EVIDENCE_PARSER_VERSION,
                    "selection_policy_version": health.ROLLING_ARTIFACT_SELECTION_POLICY_VERSION,
                    "kind": "test", "reason": "structured_failed_test", "failed_test_cases": 2,
                    "artifact_name": "azdo-internal-free-text",
                },
                "github:2:1": {"lane_id": self.azure, "artifact_name": "azdo-internal"},
            }),
        }

    def test_seed_rejects_tampering_incompatible_configuration_and_internal_urls(self):
        raw = _encode(self.config, self.OLDER, self.state)
        content = json.loads(raw)
        content["collected_at"] = self.NOW
        with self.assertRaisesRegex(ValueError, "checksum mismatch"):
            seed.decode(json.dumps(content), self.config, self.now)
        config = {**self.config, "history_retention_days": 120}
        with self.assertRaisesRegex(ValueError, "identity does not match"):
            seed.decode(raw, config, self.now)
        content["state"]["records"][0]["url"] = "https://dev.azure.com/dnceng/internal"
        content.pop("sha256")
        with self.assertRaisesRegex(ValueError, "allowlist"):
            seed.decode(json.dumps({**content, "sha256": _digest(content)}), self.config, self.now)

    def test_seed_accepts_evidence_that_hit_the_archive_entry_size_limit(self):
        attempt = self.state["evidence"]["attempts"]["github:1:1"]
        attempt.update(kind="other", reason="archive_entry_size_limit", failed_test_cases=0)
        raw = _encode(self.config, self.OLDER, self.state)

        _, decoded = seed.decode(raw, self.config, self.now)

        self.assertEqual(decoded["evidence"]["attempts"]["github:1:1"]["reason"], "archive_entry_size_limit")

    def test_decodes_mixed_producer_fixture_without_losing_ids_or_retry_provenance(self):
        fixture = Path(__file__).parent / "testdata" / "ci-health-mixed-seed-v3.json.gz"
        cutoff, state = seed.read_bytes(fixture.read_bytes(), self.config, self.now)

        self.assertEqual(cutoff, health._parse(self.OLDER))
        runs = {row["identity"]: row for row in state["records"]}
        self.assertEqual(runs["github:9007199254740993"]["source_id"], "github:microsoft/aspire")
        self.assertEqual(state["pr_ci_records"][0]["branch"], "dnceng/café-😀")
        azure = "azure:example-org/example-project/42:"
        self.assertEqual([(runs[azure + str(id_)]["final_status"], runs[azure + str(id_)]["final_conclusion"],
                           runs[azure + str(id_)]["raw_result"], runs[azure + str(id_)]["counted"])
                          for id_ in (123, 124, 125)],
                         [("completed", "success", "partiallySucceeded", True),
                          ("queued", None, "none", False),
                          ("completed", "cancelled", "canceled", False)])
        attempts = state["evidence"]["attempts"]
        self.assertEqual([(item["kind"], item["attempt"]) for item in attempts[azure + "123:1"]["retry_scopes"]],
                         [("stage", 2), ("job", 3)])
        self.assertEqual(state["seed_lane_coverage"]["azure-ci-main"]["dates"], ["2026-12-14"])

    def test_decodes_real_collector_snapshot_at_current_schema(self):
        fixture = Path(__file__).parent / "testdata" / "ci-health-real-seed-v3.json.gz"
        snapshot_now = health._parse("2026-12-24T20:03:24Z")

        cutoff, state = seed.read_bytes(fixture.read_bytes(), self.config, snapshot_now)

        self.assertEqual(cutoff, health._parse("2026-12-24T18:38:00Z"))
        self.assertEqual(len(state["records"]), 1487)
        self.assertEqual(len(state["pr_ci_records"]), 7727)
        self.assertEqual(len(state["evidence"]["attempts"]), 600)
        self.assertEqual(
            {lane["id"] for lane in state["identity"]["lanes"]},
            {"github-ci-main", "github-outerloop-main", "github-deployment-tests-main",
             "github-daily-smoke-main", "github-ci-release-6d79e9c32730",
             "github-ci-release-c6ed295dad96"},
        )

    def test_rejects_timestamp_fraction_more_precise_than_collector_schema(self):
        raw = json.loads(_encode(self.config, self.OLDER, self.state))
        raw.pop("sha256")
        raw["state"]["records"][0]["created_at"] = "2026-12-14T12:00:00.1234567Z"
        with self.assertRaisesRegex(ValueError, "noncanonical UTC timestamp"):
            seed.decode(json.dumps({**raw, "sha256": _digest(raw)}), self.config, self.now)

    def test_mixed_seed_keeps_same_build_id_in_two_azure_sources_and_renders_lane_coverage(self):
        fixture = Path(__file__).parent / "testdata" / "ci-health-mixed-seed-v3.json.gz"
        config = copy.deepcopy(self.config)
        local_lane = next(lane for lane in config["lanes"] if lane["id"] == self.azure)
        config["lanes"].append({**local_lane, "id": "azure-ci-main", "label": "Synthetic Azure CI",
                                "organization": "example-org", "project": "example-project",
                                "definition_id": 42, "definition_name": "A local display name",
                                "eligible_reasons": ["individualCI"], "diagnostics": True})
        local = copy.deepcopy(self.state)
        local["identity"] = health._rolling_source_state_identity(config)
        local["date_observed_at"] = dict.fromkeys(self.dates, "2026-12-14T13:00:00Z")
        # The local synthetic lane observed only today; its older copy of
        # build 123 must be replaced without affecting the other Azure lane.
        local["lane_coverage"] = {"azure-ci-main": {
            "dates": ["2026-12-14"], "last_full": None,
            "date_observed_at": {"2026-12-14": "2026-12-14T13:00:00Z"}}}
        local_row = {
            **local["records"][1], "id": 123, "identity": "azure-devops:123",
            "created_at": "2026-12-14T09:00:00Z", "provider_result": "succeeded",
            "initial_conclusion": "success", "final_conclusion": "success",
        }
        local["records"] = [local_row, {**local_row, "identity": "azure-devops:example-org:example-project:123",
                                       "lane_id": "azure-ci-main"}]
        with patch.dict(os.environ, {"ASPIRE_CI_SEED_FILE": str(fixture)}):
            merged, provenance, warning = run._published_state({"now": self.OLDER, "state": local}, config, self.now)
        self.assertIsNone(warning)
        self.assertEqual(provenance["kind"], "published_seed")
        self.assertCountEqual([row["identity"] for row in merged["records"] if row["id"] == 123],
                              ["azure:example-org/example-project/42:123", "azure:dnceng/internal/1602:123"])
        with TemporaryDirectory() as directory:
            path = Path(directory) / "rolling-source-state.json"
            health.write_rolling_source_state(path, merged)
            merged = health.load_rolling_source_state(path)
        self.assertIn("azure:example-org/example-project/42:123:1", merged["evidence"]["attempts"])
        report = pages.build_report({"config": config, "now": self.NOW}, merged, rendered_at=self.NOW)
        lanes = {lane["id"]: lane for lane in report["delivery"]["azure-devops"]}
        synthetic = lanes["azure-ci-main"]
        self.assertEqual([entry["outcome"]["evaluated"] if entry["outcome"] is not None else None
                          for entry in synthetic["daily"][-2:]], [None, 1])
        self.assertIsNone(synthetic["current"])
        self.assertEqual(synthetic["latest"]["observed"], "partiallySucceeded")
        self.assertEqual(synthetic["latest"]["collection_cutoff"], self.OLDER)
        self.assertEqual(lanes[self.azure]["current"]["evaluated"], 1)
        self.assertIn("https://dev.azure.com/example-org/example-project/_build/results?buildId=123",
                      pages.render_lane_html(report, "azure-ci-main"))

    def test_rejects_retired_envelope_and_state_even_with_valid_checksums(self):
        for field in ("envelope", "state"):
            with self.subTest(field=field):
                content = json.loads(_encode(self.config, self.OLDER, self.state))
                content.pop("sha256")
                if field == "envelope":
                    content["schema_version"] = 2
                else:
                    content["state"]["schema_version"] = 5
                with self.assertRaisesRegex(ValueError, "unsupported published seed"):
                    seed.read_bytes(gzip.compress(_wire(content)), self.config, self.now)

    def test_carried_failure_keeps_matching_evidence_without_listing_artifacts(self):
        record = health.carry_rolling_unverified(self.state["records"][0], self.dates[-2], self.NOW)
        key = "github:1:1"
        expected = self.state["evidence"]["attempts"][key]

        def unavailable(_):
            self.fail("a carried-forward run should not request artifacts")

        for cache in (self.state["evidence"], None):
            with self.subTest(cached=cache is not None):
                diagnostics, result = health.build_rolling_test_evidence(
                    [record], self.config, self.NOW, cache, unavailable, unavailable, force_full=True)
                actual = result["attempts"][key]
                self.assertEqual(diagnostics["runs"][0]["failure_evidence"], actual)
                if cache is not None:
                    self.assertEqual(actual, expected)
                else:
                    self.assertEqual((actual["kind"], actual["reason"]), ("other", "missing_artifact"))

    def test_artifact_that_expires_after_listing_does_not_abort_evidence_collection(self):
        record = self.state["records"][0]
        artifact = {"id": 10, "name": "logs-linux", "created_at": record["created_at"],
                    "expired": False, "size_in_bytes": 100}

        def provider(command, **kwargs):
            return subprocess.CompletedProcess(command, 1, stderr=b"GitHub API HTTP 410")

        def download(artifact, deadline, max_bytes):
            return health._download_rolling_artifact(artifact, provider, deadline=deadline, max_bytes=max_bytes)

        diagnostics, result = health.build_rolling_test_evidence(
            [record], self.config, self.NOW, None, lambda _: [artifact], download)
        evidence = result["attempts"]["github:1:1"]
        self.assertEqual((evidence["kind"], evidence["reason"]), ("other", "missing_artifact"))
        self.assertEqual(diagnostics["runs"][0]["failure_evidence"], evidence)
        self.assertEqual(record["initial_conclusion"], "failure")

    def test_unavailable_artifacts_preserve_verified_evidence_for_the_same_attempt(self):
        record = self.state["records"][0]
        artifact = {"id": 10, "name": "logs-linux", "created_at": record["created_at"],
                    "expired": False, "size_in_bytes": 100}

        def expired(*_):
            raise health._RollingArtifactGoneError("expired")

        for artifacts in ([], [artifact], [{**artifact, "expired": True}]):
            with self.subTest(artifacts=artifacts):
                _, cache = health.build_rolling_test_evidence(
                    [record], self.config, self.NOW, self.state["evidence"],
                    lambda _: artifacts, expired)
                evidence = cache["attempts"]["github:1:1"]
                self.assertEqual((evidence["kind"], evidence["failed_test_cases"]), ("test", 2))
                self.assertTrue(evidence["failed_test_cases_lower_bound"])
                self.assertEqual(evidence["incomplete_reasons"],
                                 ["expired_artifact" if artifacts and artifacts[0]["expired"] else "missing_artifact"])

        changed = {**record, "initial_completed_at": self.NOW}
        _, cache = health.build_rolling_test_evidence(
            [changed], self.config, self.NOW, self.state["evidence"], lambda _: [], expired)
        evidence = cache["attempts"]["github:1:1"]
        self.assertEqual((evidence["kind"], evidence["failed_test_cases"]), ("other", 0))

    def test_disappearing_log_preserves_verified_count_across_forced_refreshes(self):
        record = self.state["records"][0]
        timestamp = record["created_at"]

        def log(test_id):
            archive = io.BytesIO()
            with zipfile.ZipFile(archive, "w") as package:
                package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" '
                                 f'testId="{test_id}" startTime="{timestamp}" /></TestRun>')
            return archive.getvalue()

        archives = {10: log(10), 11: log(11)}
        artifacts = [{"id": artifact_id, "name": f"logs-test-{artifact_id}", "created_at": timestamp,
                      "size_in_bytes": len(content)} for artifact_id, content in archives.items()]

        def inspect(listing, previous=None, run=record):
            return health.build_rolling_test_evidence(
                [run], self.config, self.NOW, previous, lambda _: listing,
                lambda artifact, *_: archives[artifact["id"]], force_full=True)[1]

        initial = inspect(artifacts)
        self.assertEqual(initial["attempts"]["github:1:1"]["failed_test_cases"], 2)
        first = inspect(artifacts[1:], initial)
        second = inspect(artifacts[1:], first)
        for cache in (first, second):
            evidence = cache["attempts"]["github:1:1"]
            self.assertEqual(evidence["failed_test_cases"], 2)
            self.assertTrue(evidence["failed_test_cases_lower_bound"])
            self.assertEqual(evidence["incomplete_reasons"], ["missing_artifact"])
        changed = inspect(artifacts[1:], initial, {**record, "initial_completed_at": self.NOW})
        self.assertEqual(changed["attempts"]["github:1:1"]["failed_test_cases"], 1)

    def test_artifact_inspection_retries_after_a_quota_wait_exhausts_the_budget(self):
        record = self.state["records"][0]
        timestamp = record["created_at"]
        artifact = {"id": 10, "name": "logs-linux", "created_at": timestamp}
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" '
                             f'startTime="{timestamp}" /></TestRun>')
        artifact["size_in_bytes"] = len(archive.getvalue())

        clock = 0

        def download(*_):
            nonlocal clock
            clock = 201
            return archive.getvalue()

        def inspect(cache, downloader):
            return health.build_rolling_test_evidence(
                [record], self.config, self.NOW, cache, lambda _: [artifact], downloader)[1]

        with patch.object(health.time, "monotonic", side_effect=lambda: clock):
            initial = inspect(None, download)
            self.assertEqual(initial["attempts"]["github:1:1"]["reason"], "collection_time_limit")
            refresh = health.select_rolling_refresh(self.config, self.NOW, {**self.state, "evidence": initial})
            self.assertIn(timestamp[:10], refresh["selection"]["negative_evidence_retry_dates"])
            result = inspect(initial, lambda *_: archive.getvalue())["attempts"]["github:1:1"]

        self.assertEqual((result["kind"], result["failed_test_cases"]), ("test", 1))

    def test_rerun_artifact_metadata_cannot_override_first_attempt_provenance(self):
        record = {**self.state["records"][0], "latest_attempt": 2}
        timestamp = record["created_at"]
        for name, marker_name, marker, expected in (
            ("logs-linux", "test-artifact-metadata.json", {"runId": "1", "runAttempt": 2}, "artifact_outside_attempt"),
            ("logs-linux", None, None, "unverifiable_provenance"),
            ("All-TestResults", "ci-health-aggregate.json", {"version": 1, "run_id": 1, "attempt": 2},
             "unverifiable_provenance"),
        ):
            with self.subTest(name=name, marker=marker):
                archive = io.BytesIO()
                with zipfile.ZipFile(archive, "w") as package:
                    package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" '
                                     f'startTime="{timestamp}" /></TestRun>')
                    if marker_name:
                        package.writestr(marker_name, json.dumps(marker))
                evidence = health.classify_rolling_test_artifact(
                    archive.getvalue(), record, {"name": name, "created_at": timestamp})
                self.assertEqual((evidence["reason"], evidence["failed_test_cases"]), (expected, 0))

    def test_rerun_keeps_only_first_attempt_counts_proven_by_archive_labels(self):
        record = self.state["records"][0]
        timestamp = record["created_at"]

        def archive(artifact_id, labelled):
            stream = io.BytesIO()
            with zipfile.ZipFile(stream, "w") as package:
                package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" '
                                 f'testId="{artifact_id}" startTime="{timestamp}" /></TestRun>')
                if labelled:
                    package.writestr("test-artifact-metadata.json", json.dumps({"runId": "1", "runAttempt": 1}))
            return stream.getvalue()

        for labels, expected in (((True,), 1), ((False,), 0), ((False, True), 0)):
            with self.subTest(labels=labels):
                contents = {index: archive(index, labelled) for index, labelled in enumerate(labels, 10)}
                listing = [{"id": index, "name": f"logs-test-{index}", "created_at": timestamp,
                            "size_in_bytes": len(content)} for index, content in contents.items()]
                _, cache = health.build_rolling_test_evidence(
                    [record], self.config, self.NOW, None, lambda _: listing,
                    lambda artifact, *_: contents[artifact["id"]])
                _, refreshed = health.build_rolling_test_evidence(
                    [{**record, "latest_attempt": 2}], self.config, self.NOW, cache, lambda _: [],
                    lambda *_: self.fail("a missing archive cannot be downloaded"), refresh_dates={})
                evidence = refreshed["attempts"]["github:1:1"]
                self.assertEqual(evidence["failed_test_cases"], expected)
                if expected:
                    self.assertTrue(evidence["failed_test_cases_lower_bound"])
                    self.assertEqual(evidence["incomplete_reasons"], ["missing_artifact"])

    def test_incomplete_aggregate_checks_logs_and_keeps_the_larger_lower_bound(self):
        record = self.state["records"][0]
        timestamp = record["created_at"]
        log_reads = []
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr("ci-health-aggregate.json", json.dumps({
                "version": 1, "run_id": 1, "attempt": 1, "expected_sources_known": False,
                "expected_sources": [], "sources": [],
                "downloads": dict.fromkeys(("ubuntu-latest", "windows-latest", "macos-latest"), "success"),
            }))
            package.writestr("results.trx", "<TestRun>" + "".join(
                f'<UnitTestResult outcome="Failed" testId="{number}" startTime="{timestamp}" />'
                for number in range(2)) + "</TestRun>")
        aggregate = archive.getvalue()
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" testId="0" '
                             f'startTime="{timestamp}" /></TestRun>')
        log = archive.getvalue()
        artifacts = [{"name": name, "id": index, "created_at": timestamp, "size_in_bytes": len(content)}
                     for index, (name, content) in enumerate((("All-TestResults", aggregate),
                                                              ("logs-test-ubuntu-latest", log)), 10)]

        def download(artifact, *_):
            if artifact["id"] == 10:
                return aggregate
            log_reads.append(artifact["id"])
            return log

        _, cache = health.build_rolling_test_evidence(
            [record], self.config, self.NOW, None, lambda _: artifacts, download)
        evidence = cache["attempts"]["github:1:1"]
        self.assertEqual(log_reads, [11])
        self.assertEqual((evidence["kind"], evidence["failed_test_cases"]), ("test", 2))
        self.assertTrue(evidence["failed_test_cases_lower_bound"])

    def test_aggregate_requires_matching_artifact_ids_and_intact_results(self):
        record = self.state["records"][0]
        timestamp = record["created_at"]
        source = "logs-test-ubuntu-latest"
        marker = {
            "version": 1, "run_id": 1, "attempt": 1, "expected_sources_known": True,
            "expected_sources": [source], "sources": [{"id": 10, "name": source, "covered": True}],
            "downloads": dict.fromkeys(("ubuntu-latest", "windows-latest", "macos-latest"), "success"),
        }
        for artifact_id, malformed, authoritative in ((10, False, True), (11, False, False), (10, True, False)):
            with self.subTest(artifact_id=artifact_id, malformed=malformed):
                archive = io.BytesIO()
                with zipfile.ZipFile(archive, "w") as package:
                    package.writestr("ci-health-aggregate.json", json.dumps(marker))
                    package.writestr("results.trx", f'<TestRun><UnitTestResult outcome="Failed" '
                                     f'startTime="{timestamp}" /></TestRun>')
                    if malformed:
                        package.writestr("broken.trx", "<TestRun")
                evidence = health.classify_rolling_test_artifact(
                    archive.getvalue(), record, {"name": "All-TestResults", "created_at": timestamp},
                    expected_artifacts=[(artifact_id, source)])
                self.assertEqual(evidence["failed_test_cases"], 1)
                self.assertEqual(evidence["valid_aggregate"], authoritative)
                self.assertEqual(evidence["failed_test_cases_lower_bound"], not authoritative)

    def test_artifact_evidence_reuse_follows_renamed_lane(self):
        record = self.state["records"][0]
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr("results.trx", '<TestRun><UnitTestResult outcome="Failed" '
                             f'startTime="{record["created_at"]}" /></TestRun>')
        artifact = {"id": 10, "name": "logs-linux", "created_at": record["created_at"],
                    "size_in_bytes": len(archive.getvalue())}
        _, cached = health.build_rolling_test_evidence(
            [record], self.config, self.NOW, None, lambda _: [artifact], lambda *_: archive.getvalue())
        lane = "renamed-ci"
        config = {**self.config, "diagnostics_lane": lane, "primary_lane": lane,
                  "lanes": [{**item, "id": lane} if item["id"] == self.github else item
                            for item in self.config["lanes"]]}

        def unexpected_download(*_):
            self.fail("unchanged artifact should not be downloaded again")

        _, refreshed = health.build_rolling_test_evidence(
            [{**record, "lane_id": lane}], config, self.NOW, cached,
            lambda _: [artifact], unexpected_download)
        self.assertEqual(refreshed["attempts"]["github:1:1"]["lane_id"], lane)

    def test_newer_github_seed_keeps_azure_records_and_refreshes_incrementally(self):
        local = {"now": self.OLDER, "state": self.state}
        new_state = copy.deepcopy(self.state)
        new_state["records"][0]["final_conclusion"] = "success"
        new_state["pr_ci_records"][0]["final_conclusion"] = "failure"
        new_state["date_observed_at"] = dict.fromkeys(self.dates, self.NOW)
        published = seed.decode(_encode(self.config, self.NOW, new_state), self.config, self.now)
        merged = seed.merge(local, published, self.config, self.now)
        self.assertCountEqual(merged["records"], [published[1]["records"][0],
                              health._scope_cached_azure_rows(self.state)["records"][1]])
        self.assertEqual(merged["pr_ci_records"], published[1]["pr_ci_records"])
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["mode"], "incremental")
        self.assertEqual(refresh["selection"]["full_history_lanes"], [])
        self.assertEqual(refresh["pr_dates"], self.dates[-3:])

    def test_old_seed_only_fills_an_uncached_compatible_lane(self):
        old = seed.decode(_encode(self.config, self.OLDER, self.state), self.config, self.now)
        local = {"now": self.NOW, "state": copy.deepcopy(self.state)}
        self.assertIsNone(seed.merge(local, old, self.config, self.now))
        local["state"]["identity"]["lanes"] = [
            lane for lane in local["state"]["identity"]["lanes"] if lane["id"] != self.github]
        local["state"]["records"].pop(0)
        local["state"]["complete_dates"].remove(self.dates[10])
        merged = seed.merge(local, old, self.config, self.now)
        self.assertCountEqual(merged["records"], [old[1]["records"][0],
                              health._scope_cached_azure_rows(self.state)["records"][1]])
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["lane_dates"][self.github], self.dates[-3:])
        self.assertEqual(refresh["lane_dates"][self.azure], [self.dates[10], *self.dates[-3:]])

    def test_overdue_azure_reconciliation_does_not_force_github_history(self):
        local = {"now": self.OLDER, "state": copy.deepcopy(self.state)}
        local["state"]["last_full_reconciliation"] = self.dates[-10]
        remote = {**self.state, "date_observed_at": dict.fromkeys(self.dates, self.NOW)}
        published = seed.decode(_encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge(local, published, self.config, self.now)
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["mode"], "incremental")
        self.assertEqual(refresh["lane_dates"][self.github], self.dates[-3:])
        self.assertEqual(refresh["lane_dates"][self.azure], self.dates[-40:])
        self.assertEqual(refresh["pr_dates"], self.dates[-3:])
        result = health.merge_rolling_source_state(merged, [], self.config, self.NOW,
                                                  refresh["lane_dates"], refresh["mode"],
                                                  pr_refresh_dates=refresh["pr_dates"])
        self.assertEqual(result["last_full_reconciliation"], self.dates[-2])

    def test_newer_seed_retains_missing_counted_delivery_and_pr_runs(self):
        remote = copy.deepcopy(self.state)
        remote["records"].pop(0)
        remote["pr_ci_records"].clear()
        remote["date_observed_at"] = dict.fromkeys(self.dates, self.NOW)
        published = seed.decode(_encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge({"now": self.OLDER, "state": self.state}, published, self.config, self.now)
        delivery = next(row for row in merged["records"] if row["source"] == "github")
        for record, identifier in ((delivery, "github:1"), (merged["pr_ci_records"][0], "github:3")):
            self.assertEqual(record["identity"], identifier)
            self.assertEqual(record["source_refresh"]["status"], "carried_forward_unverified")
            self.assertEqual(record["source_refresh"]["first_missing_at"], self.NOW)
        self.assertEqual(merged["evidence"]["attempts"]["github:1:1"],
                         self.state["evidence"]["attempts"]["github:1:1"])

    def test_seed_merge_keeps_larger_matching_evidence_regardless_of_run_freshness(self):
        key = "github:1:1"
        for newer_is_remote in (True, False):
            with self.subTest(newer_is_remote=newer_is_remote):
                stronger = copy.deepcopy(self.state)
                weaker = copy.deepcopy(self.state)
                weaker["date_observed_at"] = dict.fromkeys(self.dates, self.NOW)
                weaker["evidence"]["attempts"][key].update(
                    kind="other", reason="missing_artifact", failed_test_cases=0, observed_at=self.NOW)
                remote, cached = (weaker, stronger) if newer_is_remote else (stronger, weaker)
                published = seed.decode(_encode(self.config, self.NOW if newer_is_remote else self.OLDER, remote),
                                        self.config, self.now)
                merged = seed.merge({"now": self.OLDER if newer_is_remote else self.NOW, "state": cached},
                                    published, self.config, self.now)
                self.assertIsNotNone(merged)
                evidence = merged["evidence"]["attempts"][key]
                self.assertEqual((evidence["kind"], evidence["failed_test_cases"], evidence["observed_at"]),
                                 ("test", 2, self.NOW))
                self.assertTrue(evidence["failed_test_cases_lower_bound"])
                self.assertEqual(evidence["incomplete_reasons"], ["missing_artifact"])

    def test_seed_merge_does_not_keep_evidence_from_a_different_attempt_window(self):
        key = "github:1:1"
        remote = copy.deepcopy(self.state)
        remote["date_observed_at"] = dict.fromkeys(self.dates, self.NOW)
        new_end = remote["records"][0]["initial_completed_at"].replace("12:00:00", "12:01:00")
        self.assertNotEqual(new_end, remote["records"][0]["initial_completed_at"])
        remote["records"][0]["initial_completed_at"] = new_end
        remote["evidence"]["attempts"][key].update(
            kind="other", reason="missing_artifact", failed_test_cases=0, initial_completed_at=new_end)
        published = seed.decode(_encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge({"now": self.OLDER, "state": self.state}, published, self.config, self.now)
        self.assertEqual(merged["evidence"]["attempts"][key], published[1]["evidence"]["attempts"][key])

    def test_seed_merge_keeps_local_labelled_first_attempt_after_rerun(self):
        key = "github:1:1"
        remote = copy.deepcopy(self.state)
        remote["date_observed_at"] = dict.fromkeys(self.dates, self.NOW)
        remote["records"][0]["latest_attempt"] = 2
        remote["evidence"]["attempts"][key].update(
            kind="other", reason="missing_artifact", failed_test_cases=0)
        published = seed.decode(_encode(self.config, self.NOW, remote), self.config, self.now)
        for labelled in (False, True):
            with self.subTest(labelled=labelled):
                cached = copy.deepcopy(self.state)
                cached["evidence"]["attempts"][key]["attempt_label_verified"] = labelled
                merged = seed.merge({"now": self.OLDER, "state": cached}, published, self.config, self.now)
                evidence = merged["evidence"]["attempts"][key]
                self.assertEqual(evidence["failed_test_cases"], 2 if labelled else 0)
                if labelled:
                    self.assertTrue(evidence["failed_test_cases_lower_bound"])

    def test_duplicate_run_prefers_newer_observation_on_its_date(self):
        remote = copy.deepcopy(self.state)
        remote["records"][0]["final_conclusion"] = "success"
        day = self.dates[10]
        remote["date_observed_at"][day] = "2026-12-14T13:00:00Z"
        remote["date_observed_at"][self.dates[-1]] = self.NOW
        published = seed.decode(_encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge({"now": self.OLDER, "state": self.state}, published, self.config, self.now)
        self.assertEqual(next(row for row in merged["records"] if row["source"] == "github")["final_conclusion"], "failure")

    def test_incompatible_lane_is_not_reused(self):
        config = copy.deepcopy(self.config)
        config["lanes"][0]["event"] = "schedule"
        remote = seed.decode(_encode(self.config, self.OLDER, self.state), config, self.now)
        merged = seed.merge(None, remote, config, self.now)
        expected = sorted([self.github, *[lane["id"] for lane in config["lanes"]
                                          if lane["provider"] == sources.AZURE]])
        self.assertEqual(health.select_rolling_refresh(config, self.NOW, merged)["selection"]
                         ["full_history_lanes"], expected)

    def test_invalid_normalized_state_falls_back_to_local_cache(self):
        def invalid_cases():
            for category in ("record id", "attempt type", "lane membership", "evidence", "coverage"):
                content = json.loads(_encode(self.config, self.OLDER, self.state))
                content.pop("sha256")
                state = content["state"]
                if category == "record id":
                    state["records"][0]["id"] = 9
                elif category == "attempt type":
                    state["records"][0]["initial_attempt"] = "1"
                elif category == "lane membership":
                    state["records"][0]["lane_id"] = "unknown"
                elif category == "evidence":
                    state["evidence"]["attempts"]["github:microsoft/aspire:1:1"]["failed_test_cases"] = "2"
                else:
                    state["coverage"][self.github]["date_observed_at"]["2020-01-01"] = self.OLDER
                yield category, gzip.compress(_wire(content))

        with TemporaryDirectory(dir=".") as directory:
            path = Path(directory) / seed.FILENAME
            for case, data in invalid_cases():
                with self.subTest(case=case):
                    path.write_bytes(data)
                    with patch.dict(os.environ, {"ASPIRE_CI_SEED_FILE": str(path)}), patch("sys.stderr") as stderr:
                        state, metadata, warning = run._published_state({"now": self.OLDER, "state": self.state},
                                                                        self.config, self.now)
                    self.assertIsNone(state)
                    self.assertIsNone(metadata)
                    self.assertIn("using local collection state", warning)
                    self.assertEqual(stderr.write.call_args_list[0].args[0], warning)

    def test_fetch_reads_one_raw_file_from_configured_branch(self):
        response = io.BytesIO(gzip.compress(_encode(self.config, self.OLDER, self.state)))
        response.headers = {}
        env = {"ASPIRE_CI_SEED_REPOSITORY": "radical/aspire", "ASPIRE_CI_SEED_BRANCH": "test/seed"}
        with patch.dict(os.environ, env, clear=True), patch(
                "urllib.request.urlopen", return_value=response) as urlopen:
            timestamp, _ = seed.get(self.config, self.now)
        self.assertEqual(timestamp, health._parse(self.OLDER))
        urlopen.assert_called_once()
        self.assertEqual(urlopen.call_args.args[0].full_url,
                         "https://raw.githubusercontent.com/radical/aspire/refs/heads/test/seed/ci-health-seed.json.gz")

    def test_oversized_download_and_file_are_rejected(self):
        with TemporaryDirectory(dir=".") as directory, patch.object(seed, "MAX_COMPRESSED_BYTES", 64):
            path = Path(directory) / seed.FILENAME
            path.write_bytes(b"x" * 65)
            with patch.dict(os.environ, {"ASPIRE_CI_SEED_FILE": str(path)}):
                with self.assertRaisesRegex(ValueError, "compressed size"):
                    seed.get(self.config, self.now)
            response = io.BytesIO(b"x" * 65536)
            response.headers = {}
            with patch.dict(os.environ, {}, clear=True), patch(
                    "urllib.request.urlopen", return_value=response):
                with self.assertRaisesRegex(ValueError, "compressed size"):
                    seed.get(self.config, self.now)

    def test_unreachable_seed_reports_its_location(self):
        with patch.dict(os.environ, {"ASPIRE_CI_SEED_REPOSITORY": "radical/aspire"}, clear=True), patch(
                "urllib.request.urlopen", side_effect=OSError("HTTP Error 404: Not Found")):
            with self.assertRaisesRegex(ValueError, r"radical/aspire@memory/ci-health: HTTP Error 404"):
                seed.get(self.config, self.now)

    def test_count_limit_applies_before_records_are_exposed(self):
        raw = _encode(self.config, self.OLDER, self.state)
        for limit in ("MAX_RECORDS", "MAX_EVIDENCE"):
            with patch.object(seed, limit, 0), self.assertRaisesRegex(ValueError, "count limit"):
                seed.decode(raw, self.config, self.now)

    def test_aged_seed_cannot_write_dates_outside_current_retention(self):
        raw = _encode(self.config, self.OLDER, self.state)
        later = self.now + health.dt.timedelta(days=1)
        _, state = seed.decode(raw, self.config, later)
        self.assertEqual(state["complete_dates"], self.dates[1:])
        self.assertEqual(state["pr_ci_complete_dates"], self.dates[1:])

    def test_cache_lock_blocks_a_live_writer_and_releases_when_it_dies(self):
        with TemporaryDirectory() as directory:
            store = SharedJsonStore(directory)
            dataset, identity = "ci-health", {"repository": "example/repo"}
            child = """
import sys
from shared_json_store import SharedJsonStore

class PausedStore(SharedJsonStore):
    def read(self, dataset, identity):
        print("locked", flush=True)
        sys.stdin.read()
        return super().read(dataset, identity)

PausedStore(sys.argv[1]).write("ci-health", {"repository": "example/repo"}, {"generation": 1})
"""
            with subprocess.Popen([sys.executable, "-c", child, directory],
                                  env={**os.environ, "PYTHONPATH": str(Path(run.__file__).parent)},
                                  text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as writer:
                try:
                    self.assertEqual(writer.stdout.readline(), "locked\n")
                    with self.assertRaises(StoreConflict):
                        store.write(dataset, identity, {"generation": 2})
                finally:
                    writer.kill()
                    writer.wait(timeout=5)

            store.write(dataset, identity, {"generation": 2})
            self.assertEqual(store.read(dataset, identity)["payload"], {"generation": 2})

    def test_legacy_cache_is_reused_after_presentation_settings_change(self):
        payload = {"now": self.OLDER, "state": self.state,
                   "public": {"config": self.config, "collection": {"complete": True}}}
        # The old key included display settings even though the provider data
        # does not depend on them.
        legacy_config = {key: value for key, value in self.config.items() if key != "lanes"}
        legacy_config["pr_ci"] = {key: value for key, value in self.config["pr_ci"].items()
                                  if key != "skip_success_under_minutes"}
        legacy_identity = {**run._identity(self.config), "config": legacy_config}
        edited = {**self.config, "health_thresholds": {"green": 75, "orange": 55},
                  "pr_ci": {**self.config["pr_ci"], "label": "Pull request checks"}}
        with TemporaryDirectory() as directory:
            store = SharedJsonStore(directory)
            store.write(run.DATASET, legacy_identity, payload)

            recovered, _, _ = run._seed(store, edited, self.now)
            self.assertIsNotNone(recovered)
            self.assertEqual(recovered["state"]["records"], self.state["records"])

            changed_workflow = {**edited, "pr_ci": {**edited["pr_ci"], "workflow": "different.yml"}}
            self.assertIsNone(run._seed(store, changed_workflow, self.now)[0])

    def test_fallback_cache_skips_payload_changed_without_updating_digest(self):
        payload = {"now": self.OLDER, "state": self.state,
                   "public": {"config": self.config, "collection": {"complete": True}}}
        with TemporaryDirectory() as directory:
            store = SharedJsonStore(directory)
            identity = {**run._identity(self.config), "previous_key": True}
            store.write(run.DATASET, identity, payload)
            path = store.path(run.DATASET, identity)
            envelope = json.loads(path.read_bytes())
            envelope["payload"]["state"]["records"][0]["final_conclusion"] = "success"
            path.write_text(json.dumps(envelope), encoding="utf-8")

            _, _, source = run._seed(store, self.config, self.now)
            self.assertEqual(source, "cold")

    def test_source_state_round_trips_with_windows_default_newlines(self):
        open_temp = health.tempfile.NamedTemporaryFile

        def windows_temp(*args, **kwargs):
            if "b" not in args[0]:
                kwargs.setdefault("newline", "\r\n")
            return open_temp(*args, **kwargs)

        with TemporaryDirectory() as directory, \
                patch.object(health.tempfile, "NamedTemporaryFile", side_effect=windows_temp):
            path = Path(directory) / "rolling-source-state.json"
            health.write_rolling_source_state(path, self.state)
            restored = health.load_rolling_source_state(path)
            self.assertCountEqual(restored["records"], self.state["records"])
            self.assertEqual(restored["evidence"], self.state["evidence"])

    def test_success_cleanup_preserves_report_and_shared_seed(self):
        with TemporaryDirectory(dir=".") as directory:
            root = Path(directory).resolve()
            store = SharedJsonStore(root / "cache")
            stored = store.write(run.DATASET, run._identity(self.config),
                                 {"now": self.OLDER, "state": self.state, "public": {
                                     "config": self.config, "collection": {"complete": True}}})
            stale = store.path(run.DATASET, {"prior": "identity"})
            stale.write_bytes(b"old cache")
            current = store.path(run.DATASET, run._identity(self.config))
            for path in (stale, current):
                old = time.time() - 8 * 24 * 60 * 60
                os.utime(path, (old, old))
            fresh = store.path(run.DATASET, {"fresh": "other identity"})
            fresh.write_bytes(b"fresh cache")
            audit = root / "output"
            files = ("run-summary.json", "work/index.html", "work/lanes/main.html", "work/pages-health.json")
            waste = ("work/raw-github/runs.json", "work/prepared/runs.json", "work/collection-inputs/inputs.json",
                     "work/rolling-state/dates/day.json", "work/release-discovery/coverage.json",
                     "work/rolling-health.json", "work/rolling-health-public.json")
            for name in (*files, *waste):
                path = audit / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("report data")
            sizes = run._cleanup(audit, store, run.DATASET, run._identity(self.config))

            self.assertEqual(sorted(str(path.relative_to(audit)) for path in audit.rglob("*") if path.is_file()),
                             sorted(files))
            self.assertEqual(sizes["before_bytes"] - sizes["after_bytes"],
                             len(waste) * len("report data") + len("old cache"))
            self.assertEqual(fresh.read_bytes(), b"fresh cache")
            fresh.unlink()
            payload, digest, source = run._seed(store, self.config, self.now)
            self.assertEqual((payload, digest, source), (stored["payload"], stored["sha256"], "canvas_cache"))
            found, _ = run._scan_seed(store, run.DATASET, self.config, self.now)
            self.assertEqual(found, payload)
