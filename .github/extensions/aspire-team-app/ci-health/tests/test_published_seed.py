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
from urllib.error import HTTPError
import zipfile

import ci_health as health
import publish_seed
import published_seed as seed
import run
import sources
from shared_json_store import SharedJsonStore, StoreConflict, _digest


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

    def test_publish_projects_sources_and_payload_to_github(self):
        github_config = publish_seed.github_config(self.raw_config)
        self.assertEqual({item["provider"] for item in github_config["sources"]}, {sources.GITHUB})

        raw = seed.encode(self.config, self.OLDER, self.state)
        _, state = seed.read_bytes(gzip.compress(raw), self.config, self.now)
        self.assertEqual([row["id"] for row in state["records"]], [1])
        self.assertEqual([row["id"] for row in state["pr_ci_records"]], [3])
        self.assertEqual(list(state["evidence"]["attempts"]), ["github:1:1"])
        self.assertEqual(state["pr_ci_records"][0]["branch"], "dnceng/public-fix")
        self.assertNotRegex(raw.decode(), r"azure-devops|dev\.azure\.com|azdo-internal|azdo-source-index")
        self.assertNotIn("artifact_name", state["evidence"]["attempts"]["github:1:1"])
        self.assertIsNone(state["records"][0]["rerun_actor"])

    def test_seed_rejects_tampering_incompatible_configuration_and_internal_urls(self):
        raw = seed.encode(self.config, self.OLDER, self.state)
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
        raw = seed.encode(self.config, self.OLDER, self.state)

        _, decoded = seed.decode(raw, self.config, self.now)

        self.assertEqual(decoded["evidence"]["attempts"]["github:1:1"]["reason"], "archive_entry_size_limit")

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

    def test_weekly_recheck_reuses_history_at_minimum_retention(self):
        config = sources.compile_config(
            publish_seed.github_config({**self.raw_config, "history_retention_days": 30}))
        days = self.dates[-30:]
        state = {**self.state, "records": [], "pr_ci_records": [],
                 "evidence": health._rolling_test_evidence_cache({}),
                 "complete_dates": days, "pr_ci_complete_dates": days,
                 "date_observed_at": {day: self.OLDER for day in days},
                 "last_full_reconciliation": days[-10]}
        published = seed.decode(seed.encode(config, self.NOW, state), config, self.now)
        merged = seed.merge(None, published, config, self.now)
        refresh = health.select_rolling_refresh(config, self.NOW, merged)
        self.assertEqual(refresh["pr_dates"], days[1:])
        self.assertEqual(refresh["lane_dates"][self.github], days[1:])

    def test_newer_github_seed_keeps_azure_records_and_refreshes_incrementally(self):
        local = {"now": self.OLDER, "state": self.state}
        new_state = copy.deepcopy(self.state)
        new_state["records"][0]["final_conclusion"] = "success"
        new_state["pr_ci_records"][0]["final_conclusion"] = "failure"
        published = seed.decode(seed.encode(self.config, self.NOW, new_state), self.config, self.now)
        merged = seed.merge(local, published, self.config, self.now)
        self.assertEqual(merged["records"], [published[1]["records"][0], self.state["records"][1]])
        self.assertEqual(merged["pr_ci_records"], published[1]["pr_ci_records"])
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["mode"], "incremental")
        self.assertEqual(refresh["selection"]["full_history_lanes"], [])
        self.assertEqual(refresh["pr_dates"], self.dates[-3:])

    def test_old_seed_only_fills_an_uncached_compatible_lane(self):
        old = seed.decode(seed.encode(self.config, self.OLDER, self.state), self.config, self.now)
        local = {"now": self.NOW, "state": copy.deepcopy(self.state)}
        self.assertIsNone(seed.merge(local, old, self.config, self.now))
        local["state"]["identity"]["lanes"] = [
            lane for lane in local["state"]["identity"]["lanes"] if lane["id"] != self.github]
        local["state"]["records"].pop(0)
        local["state"]["complete_dates"].remove(self.dates[10])
        merged = seed.merge(local, old, self.config, self.now)
        self.assertEqual(merged["records"], [old[1]["records"][0], self.state["records"][1]])
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["lane_dates"][self.github], self.dates[-3:])
        self.assertEqual(refresh["lane_dates"][self.azure], [self.dates[10], *self.dates[-3:]])

    def test_overdue_azure_reconciliation_does_not_force_github_history(self):
        local = {"now": self.OLDER, "state": copy.deepcopy(self.state)}
        local["state"]["last_full_reconciliation"] = self.dates[-10]
        published = seed.decode(seed.encode(self.config, self.NOW, self.state), self.config, self.now)
        merged = seed.merge(local, published, self.config, self.now)
        refresh = health.select_rolling_refresh(self.config, self.NOW, merged)
        self.assertEqual(refresh["mode"], "incremental")
        self.assertEqual(refresh["lane_dates"][self.github], self.dates[-3:])
        self.assertEqual(refresh["lane_dates"][self.azure], self.dates[-health.ROLLING_RECHECK_DAYS:])
        self.assertEqual(refresh["pr_dates"], self.dates[-3:])
        result = health.merge_rolling_source_state(merged, [], self.config, self.NOW,
                                                  refresh["lane_dates"], refresh["mode"],
                                                  pr_refresh_dates=refresh["pr_dates"])
        self.assertEqual(result["last_full_reconciliation"], self.dates[-2])

    def test_newer_seed_retains_missing_counted_delivery_and_pr_runs(self):
        remote = copy.deepcopy(self.state)
        remote["records"].pop(0)
        remote["pr_ci_records"].clear()
        published = seed.decode(seed.encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge({"now": self.OLDER, "state": self.state}, published, self.config, self.now)
        for record, identifier in ((merged["records"][0], "github:1"), (merged["pr_ci_records"][0], "github:3")):
            self.assertEqual(record["identity"], identifier)
            self.assertEqual(record["source_refresh"]["status"], "carried_forward_unverified")
            self.assertEqual(record["source_refresh"]["first_missing_at"], self.NOW)
        self.assertEqual(merged["evidence"]["attempts"]["github:1:1"],
                         self.state["evidence"]["attempts"]["github:1:1"])

    def test_duplicate_run_prefers_newer_observation_on_its_date(self):
        remote = copy.deepcopy(self.state)
        remote["records"][0]["final_conclusion"] = "success"
        day = self.dates[10]
        remote["date_observed_at"][day] = "2026-12-14T13:00:00Z"
        published = seed.decode(seed.encode(self.config, self.NOW, remote), self.config, self.now)
        merged = seed.merge({"now": self.OLDER, "state": self.state}, published, self.config, self.now)
        self.assertEqual(merged["records"][0]["final_conclusion"], "failure")

    def test_incompatible_lane_is_not_reused(self):
        config = copy.deepcopy(self.config)
        config["lanes"][0]["event"] = "schedule"
        remote = seed.decode(seed.encode(self.config, self.OLDER, self.state), config, self.now)
        merged = seed.merge(None, remote, config, self.now)
        expected = sorted([self.github, *[lane["id"] for lane in config["lanes"]
                                          if lane["provider"] == sources.AZURE]])
        self.assertEqual(health.select_rolling_refresh(config, self.NOW, merged)["selection"]
                         ["full_history_lanes"], expected)

    def test_invalid_normalized_state_falls_back_to_local_cache(self):
        def invalid_cases():
            for category in ("record id", "attempt type", "lane membership", "evidence", "coverage"):
                content = json.loads(seed.encode(self.config, self.OLDER, self.state))
                content.pop("sha256")
                state = content["state"]
                if category == "record id":
                    state["records"][0]["id"] = 9
                elif category == "attempt type":
                    state["records"][0]["initial_attempt"] = "1"
                elif category == "lane membership":
                    state["records"][0]["lane_id"] = "unknown"
                elif category == "evidence":
                    state["evidence"]["attempts"]["github:1:1"]["failed_test_cases"] = "2"
                else:
                    state["complete_dates"].append("2020-01-01")
                yield category, gzip.compress(json.dumps({**content, "sha256": _digest(content)}).encode())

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
        response = io.BytesIO(gzip.compress(seed.encode(self.config, self.OLDER, self.state)))
        response.headers = {}
        env = {"ASPIRE_CI_SEED_REPOSITORY": "radical/aspire", "ASPIRE_CI_SEED_BRANCH": "test/seed"}
        with patch.dict(os.environ, env, clear=True), patch(
                "urllib.request.urlopen", return_value=response) as urlopen:
            timestamp, _ = seed.get(self.config, self.now)
        self.assertEqual(timestamp, health._parse(self.OLDER))
        urlopen.assert_called_once()
        self.assertEqual(urlopen.call_args.args[0].full_url,
                         "https://raw.githubusercontent.com/radical/aspire/refs/heads/test/seed/ci-health-seed.json.gz")

    def test_short_http_body_retries_before_decoding(self):
        data = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
        short = io.BytesIO(data[:-8])
        short.headers = {"Content-Length": str(len(data))}
        complete = io.BytesIO(data)
        complete.headers = short.headers
        with patch.dict(os.environ, {}, clear=True), patch(
                "urllib.request.urlopen", side_effect=[short, complete]) as urlopen, patch("sys.stderr"):
            state, source = publish_seed._load_prior_state(self.config, self.now, "microsoft/aspire", False)
        self.assertIn("published", source)
        self.assertEqual(state["records"][0]["id"], 1)
        self.assertEqual(urlopen.call_count, 2)

    def test_truncated_gzip_without_content_length_retries(self):
        data = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
        with patch.dict(os.environ, {}, clear=True), patch.object(
                seed, "_download", side_effect=[data[:-8], data]) as download, patch("sys.stderr"):
            state, _ = publish_seed._load_prior_state(self.config, self.now, "microsoft/aspire", False)
        self.assertEqual(state["records"][0]["id"], 1)
        self.assertEqual(download.call_count, 2)

    def test_collection_reads_the_captured_commit_not_the_branch(self):
        expected = "a" * 40
        data = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
        response = io.BytesIO(data)
        response.headers = {}
        with patch.dict(os.environ, {}, clear=True), patch(
                "urllib.request.urlopen", return_value=response) as urlopen:
            state, _ = publish_seed._load_prior_state(
                self.config, self.now, "microsoft/aspire", False, expected_head=expected)
        self.assertEqual(state["records"][0]["id"], 1)
        self.assertEqual(urlopen.call_args.args[0].full_url,
                         f"https://raw.githubusercontent.com/microsoft/aspire/{expected}/{seed.FILENAME}")

    def test_manual_dispatch_on_non_default_ref_stops_before_collection(self):
        env = {**self.ACTIONS, "GITHUB_EVENT_NAME": "workflow_dispatch",
               "CI_HEALTH_DEFAULT_BRANCH": "main", "GITHUB_REF": "refs/heads/topic"}
        with patch.dict(os.environ, env, clear=True), patch("sys.stderr") as stderr, patch.object(
                publish_seed, "collect", side_effect=AssertionError("started collection")):
            with self.assertRaises(SystemExit):
                publish_seed.main(["--out-dir", "not-written", "--remote", "origin"])
        self.assertIn("only allowed from the repository default branch", stderr.write.call_args.args[0])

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

    def test_scheduled_read_failure_retries_once_without_collecting_or_publishing(self):
        for error in (TimeoutError("timed out"), HTTPError("", 503, "unavailable", {}, io.BytesIO()),
                      HTTPError("", 403, "forbidden", {}, io.BytesIO())):
            with self.subTest(error=error), TemporaryDirectory(dir=".") as directory, \
                    patch.dict(os.environ, self.ACTIONS, clear=True), \
                    patch.object(publish_seed, "_remote_head", return_value="a" * 40), \
                    patch.object(seed, "_download", side_effect=error) as download, \
                    patch.object(sources, "discover", side_effect=AssertionError("started collection")), \
                    patch("sys.stderr"), \
                    patch.object(publish_seed, "publish") as publish:
                with self.assertRaisesRegex(ValueError, "could not read published seed"):
                    publish_seed.main(["--out-dir", directory, "--publish"])
                self.assertEqual(download.call_count, 2)
                publish.assert_not_called()

    def test_raw_404_only_bootstraps_if_git_confirms_missing_branch(self):
        error = HTTPError("", 404, "not found", {}, io.BytesIO())
        for status in (0, 2, 128):
            with self.subTest(status=status), patch.object(seed, "_download", side_effect=error), \
                    patch.object(publish_seed.subprocess, "run", return_value=subprocess.CompletedProcess(
                        [], status, stdout=f"{'a' * 40}\trefs/heads/{seed.BRANCH}\n" if status == 0 else "",
                        stderr="unavailable" if status == 128 else "")), patch("sys.stderr"), \
                    patch.dict(os.environ, {}, clear=True):
                if status == 2:
                    prior, reason = publish_seed._load_prior_state(self.config, self.now, "microsoft/aspire", False)
                    self.assertIsNone(prior)
                    self.assertIn("bootstrap", reason)
                else:
                    with self.assertRaises(ValueError):
                        publish_seed._load_prior_state(self.config, self.now, "microsoft/aspire", False)

    def test_retention_change_and_changed_lane_reuse_other_lanes_and_pr_dates(self):
        old_config = sources.compile_config(publish_seed.github_config(self.raw_config))
        config = copy.deepcopy(old_config)
        changed = next(lane for lane in config["lanes"] if lane["id"] != self.github)
        changed["event"] = "schedule" if changed["event"] != "schedule" else "push"
        config["history_retention_days"] = 91
        response = gzip.compress(seed.encode(old_config, self.OLDER, self.state))
        with patch.dict(os.environ, {}, clear=True), patch.object(seed, "_download", return_value=response):
            prior, _ = publish_seed._load_prior_state(config, self.now, "microsoft/aspire", False)
        refresh = health.select_rolling_refresh(config, self.NOW, prior)
        self.assertEqual(refresh["selection"]["full_history_lanes"], [changed["id"]])
        self.assertEqual(refresh["lane_dates"][self.github], ["2026-09-15", *self.dates[-3:]])
        self.assertEqual(refresh["pr_dates"], refresh["lane_dates"][self.github])
        self.assertEqual([row["id"] for row in prior["records"]], [1])
        self.assertIn("github:1:1", prior["evidence"]["attempts"])

    def test_pr_workflow_change_reuses_delivery_history(self):
        config = copy.deepcopy(self.config)
        config["pr_ci"]["workflow"] = "replacement.yml"
        response = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
        with patch.dict(os.environ, {}, clear=True), patch.object(seed, "_download", return_value=response):
            prior, _ = publish_seed._load_prior_state(config, self.now, "microsoft/aspire", False)
        config["lanes"] = [lane for lane in config["lanes"] if lane["provider"] == sources.GITHUB]
        refresh = health.select_rolling_refresh(config, self.NOW, prior)
        self.assertEqual(refresh["lane_dates"][self.github], self.dates[-3:])
        self.assertEqual(refresh["pr_dates"], self.dates)
        self.assertEqual(prior["pr_ci_records"], [])
        self.assertIn("github:1:1", prior["evidence"]["attempts"])

    def test_unknown_seed_schema_does_not_start_collection(self):
        envelope = json.loads(seed.encode(self.config, self.OLDER, self.state))
        del envelope["sha256"]
        envelope["schema_version"] += 1
        response = gzip.compress(json.dumps({**envelope, "sha256": _digest(envelope)}).encode())
        with TemporaryDirectory(dir=".") as directory, patch.dict(os.environ, self.ACTIONS, clear=True), \
                patch.object(publish_seed, "_remote_head", return_value="a" * 40), \
                patch.object(seed, "_download", return_value=response) as download, \
                patch.object(sources, "discover", side_effect=AssertionError("started collection")), \
                patch.object(publish_seed, "publish") as publish:
            with self.assertRaisesRegex(ValueError, "unsupported published seed schema"):
                publish_seed.main(["--out-dir", directory, "--publish"])
            download.assert_called_once()
            publish.assert_not_called()

    def test_rebuild_flag_is_only_accepted_on_manual_dispatch(self):
        with patch.dict(os.environ, self.ACTIONS, clear=True), patch("sys.stderr"), self.assertRaises(SystemExit):
            publish_seed.main(["--out-dir", "not-written", "--publish", "--rebuild"])
        env = {**self.ACTIONS, "CI_HEALTH_DEFAULT_BRANCH": "main", "GITHUB_EVENT_NAME": "workflow_dispatch"}
        with patch.dict(os.environ, env, clear=True), \
                patch.object(publish_seed, "_remote_head", return_value="a" * 40), \
                patch.object(publish_seed, "collect", side_effect=ValueError("started manual collection")):
            with self.assertRaisesRegex(ValueError, "started manual collection"):
                publish_seed.main(["--out-dir", "not-written", "--publish", "--rebuild"])

    def test_scheduled_run_refuses_a_seed_with_no_retained_dates(self):
        response = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
        with TemporaryDirectory(dir=".") as directory, patch.dict(os.environ, self.ACTIONS, clear=True), \
                patch.object(publish_seed, "_remote_head", return_value="a" * 40), \
                patch.object(run, "_now", return_value=self.now + health.dt.timedelta(days=100)), \
                patch.object(seed, "_download", return_value=response), \
                patch.object(sources, "discover", return_value=({}, None)), \
                patch.object(publish_seed.GitHubQuota, "__call__", side_effect=AssertionError("started collection")), \
                patch.object(publish_seed, "publish") as publish:
            with self.assertRaisesRegex(ValueError, "would rebuild all CI history"):
                publish_seed.main(["--out-dir", directory, "--publish"])
            publish.assert_not_called()

    def test_count_limit_applies_before_records_are_exposed(self):
        raw = seed.encode(self.config, self.OLDER, self.state)
        for limit in ("MAX_RECORDS", "MAX_EVIDENCE"):
            with patch.object(seed, limit, 0), self.assertRaisesRegex(ValueError, "count limit"):
                seed.decode(raw, self.config, self.now)

    def test_aged_seed_cannot_write_dates_outside_current_retention(self):
        raw = seed.encode(self.config, self.OLDER, self.state)
        later = self.now + health.dt.timedelta(days=1)
        _, state = seed.decode(raw, self.config, later)
        self.assertEqual(state["complete_dates"], self.dates[1:])
        self.assertEqual(state["pr_ci_complete_dates"], self.dates[1:])

    def test_primary_quota_waits_for_reset_then_retries(self):
        gh = ["gh", "api", "repos/microsoft/aspire/actions/runs"]
        response = subprocess.CompletedProcess(gh, 1, stderr="gh: API rate limit exceeded (HTTP 403)")
        head = "HTTP/2 200 OK\r\nX-Ratelimit-Reset: 120\r\nX-Ratelimit-Resource: core\r\n"
        calls = [response, subprocess.CompletedProcess([], 0, stdout=head),
                 subprocess.CompletedProcess(gh, 0, stderr="")]
        with patch.object(publish_seed.subprocess, "run", side_effect=calls) as runner, patch("sys.stderr"):
            waited = []
            quota = publish_seed.GitHubQuota(25, runner=runner, sleep=waited.append, clock=lambda: 100)
            self.assertEqual(quota(gh).returncode, 0)
            self.assertEqual(waited, [21])
            self.assertEqual(quota.remaining, 4)
            self.assertEqual([call.args[0][-1] for call in runner.call_args_list],
                             [gh[-1], "rate_limit", gh[-1]])

    def test_collection_quota_failure_does_not_replace_previous_seed(self):
        response = subprocess.CompletedProcess([], 1, stderr="gh: API rate limit exceeded (HTTP 403)")
        with patch.object(publish_seed.subprocess, "run", return_value=response) as runner:
            quota = publish_seed.GitHubQuota(0, runner=runner)
            with self.assertRaises(publish_seed.QuotaExhausted):
                quota(["gh", "api", "repos/microsoft/aspire/actions/runs"])
            self.assertTrue(quota.exhausted)
            runner.assert_called_once()
        def collect(*args, **kwargs):
            quota(["gh", "api", "repos/microsoft/aspire/actions/runs"])
        with patch.dict(os.environ, self.ACTIONS, clear=True), \
                patch.object(publish_seed, "_remote_head", return_value="a" * 40), patch.object(
                publish_seed, "collect", side_effect=collect), patch.object(publish_seed, "publish") as publish:
            with self.assertRaisesRegex(publish_seed.QuotaExhausted, "budget exhausted"):
                publish_seed.main(["--out-dir", "not-written", "--publish"])
            publish.assert_not_called()

    def test_rate_limit_reset_cannot_extend_collector_deadline(self):
        gh = ["gh", "api", "repos/microsoft/aspire/actions/runs"]
        elapsed = 100
        calls = [
            subprocess.CompletedProcess(gh, 1, stderr="API rate limit exceeded"),
            subprocess.CompletedProcess([], 0, stdout="X-Ratelimit-Reset: 300\nX-Ratelimit-Resource: core\n"),
            subprocess.CompletedProcess(gh, 0, stdout="{}"),
        ]

        def clock():
            return elapsed

        def sleep(seconds):
            nonlocal elapsed
            elapsed += seconds

        with patch.object(publish_seed.subprocess, "run", side_effect=calls) as runner, \
                patch.object(publish_seed.time, "monotonic", side_effect=clock):
            quota = publish_seed.GitHubQuota(500, runner=runner, sleep=sleep, clock=clock)
            with self.assertRaises(publish_seed.QuotaExhausted):
                health._run_collector_command(gh, quota, monotonic=clock, budget=120)
        self.assertEqual(elapsed, 100)
        self.assertEqual(runner.call_count, 2)

    def test_bootstrap_validates_file_before_publishing_exact_bytes(self):
        with TemporaryDirectory(dir=".") as directory, patch.dict(os.environ, {}, clear=True), \
                patch.object(publish_seed, "_remote_head", return_value="a" * 40), patch.object(
                publish_seed, "publish", return_value="new-head") as publish, patch("sys.stdout"):
            path = Path(directory) / seed.FILENAME
            args = ["--publish", "--seed-file", str(path), "--remote", "fork"]
            path.write_bytes(gzip.compress(b"{}"))
            with self.assertRaisesRegex(ValueError, "unsupported published seed schema"):
                publish_seed.main(args)
            publish.assert_not_called()
            data = gzip.compress(seed.encode(self.config, self.OLDER, self.state))
            path.write_bytes(data)
            with patch.object(run, "_now", return_value=self.now):
                publish_seed.main(args)
            publish.assert_called_once_with(data, "fork", "a" * 40)

    def test_publish_replaces_local_data_branch_with_only_the_latest_seed(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            repo = root / "checkout"
            remote = root / "remote"
            subprocess.run(["git", "--no-pager", "init", "-q", repo], check=True)
            subprocess.run(["git", "--no-pager", "init", "-q", "--bare", remote], check=True)
            env = {**os.environ, "PYTHONPATH": str(Path(publish_seed.__file__).parent),
                   "GITHUB_ACTIONS": "true"}

            def git(*args):
                return subprocess.check_output(["git", "--no-pager", "--git-dir", remote, *args])

            def publish(data, expected, *, check=True):
                return subprocess.run(
                    [sys.executable, "-c",
                     "import sys, publish_seed; publish_seed.publish(sys.stdin.buffer.read(), *sys.argv[1:])",
                     str(remote), expected],
                    input=data, cwd=repo, env=env, check=check, capture_output=True)

            ref = f"refs/heads/{seed.BRANCH}"
            publish(gzip.compress(b"previous seed"), "")
            previous = git("rev-parse", ref).decode().strip()
            data = gzip.compress(b"latest seed")
            publish(data, previous)
            for stale in ("", previous):
                rejected = publish(gzip.compress(b"stale seed"), stale, check=False)
                self.assertNotEqual(rejected.returncode, 0)
                self.assertIn(b"stale info", rejected.stderr)
            self.assertEqual(git("rev-list", "--count", ref).strip(), b"1")
            self.assertEqual(git("ls-tree", "--name-only", ref).decode().splitlines(), [seed.FILENAME])
            self.assertEqual(git("show", f"{ref}:{seed.FILENAME}"), data)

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
