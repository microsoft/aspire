"""Tests for CI health collection, reporting, and lane caching."""

import copy
import datetime as dt
import json
import re
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import ci_health as health
import rolling_pages as pages
import run
from shared_json_store import SharedJsonStore


def _period(passed, failed):
    evaluated = passed + failed
    return {"passed": passed, "failed": failed, "evaluated": evaluated, "carried_forward": 0,
            "rate": 100 * passed / evaluated if evaluated else None}


def _lane(lane_id, label, current, prior, recent=(), **extra):
    return {
        "id": lane_id, "label": label, "url": "https://example.test/" + lane_id,
        "current": current, "prior": prior,
        "recent": [{"initial": outcome, "triggered_at": "2026-12-01T10:00:00Z"} for outcome in recent],
        "daily": [{"date": "2026-12-14", "outcome": _period(1, 2), "partial": True}],
        **extra,
    }


def _pr_stats(green, failed, final_green):
    return {"evaluated": green + failed, "initial_green": green, "initial_failed": failed, "final_green": final_green}


def _report(delivery, lower=(), pr_current=None, pr_prior=None):
    return {
        "delivery": {"github-actions": list(delivery), "azure-devops": []},
        "lower_cadence": list(lower),
        "pr_ci": {"url": "https://example.test/pr", "current": pr_current, "prior": pr_prior, "last_48h": pr_current},
        "health_targets": {"rolling_ci": 100, "pr_first_try": 70},
        "health_thresholds": {"green": 75, "orange": 50},
        "current_dates": ["2026-12-14"],
    }


class LaneStatusesTests(unittest.TestCase):
    def statuses(self, report):
        return {lane["id"]: lane for lane in pages.lane_statuses(report)}

    def test_active_lanes_use_the_rated_window_and_trend(self):
        lanes = self.statuses(_report([
            _lane("github-ci-main", "GitHub CI — main", _period(24, 26), _period(85, 15), last_48h=_period(4, 6)),
            _lane("github-ci-release-a", "GitHub CI — release/1.0", _period(6, 4), _period(3, 7)),
        ]))

        main, release = lanes["github-ci-main"], lanes["github-ci-release-a"]
        self.assertEqual((main["group"], main["tone"], main["priorTone"], main["status"], main["idle"]),
                         ("Main", "danger", "success", "Turned red", None))
        self.assertEqual((release["group"], release["tone"], release["status"]), ("Release", "warning", "Watch"))
        self.assertEqual(main["anchor"], "lane-github-ci-main")
        self.assertEqual(main["daily"], [{"date": "2026-12-14", "passed": 1, "failed": 2, "partial": True}])
        self.assertEqual(main["last48h"], _period(4, 6))
        self.assertEqual(main["runs"], [])

    def test_lanes_are_grouped_by_branch_not_by_lane_id(self):
        lanes = self.statuses(_report([
            _lane("native-hosting-main", "Native hosting — main", _period(5, 0), _period(5, 0), branch="main"),
            _lane("native-hosting-release-a", "Native hosting — release/1.0", _period(5, 0), _period(5, 0),
                  branch="release/1.0"),
            _lane("azdo-signing-main", "AzDO signing — main", _period(5, 0), _period(5, 0), branch="refs/heads/main"),
        ]))

        self.assertEqual({lane_id: lane["group"] for lane_id, lane in lanes.items() if lane_id != "github-pr-ci"},
                         {"native-hosting-main": "Main", "native-hosting-release-a": "Release",
                          "azdo-signing-main": "Main"})

    def test_idle_lane_takes_its_tone_from_the_last_first_try_outcome(self):
        lanes = self.statuses(_report([
            _lane("github-ci-release-a", "GitHub CI — release/1.0", _period(0, 0), _period(0, 1), ["failure"]),
            _lane("github-ci-release-b", "GitHub CI — release/2.0", _period(0, 0), _period(1, 0), ["failure", "success"]),
            _lane("github-ci-release-c", "GitHub CI — release/3.0", _period(0, 0), None),
        ]))

        failed, passed, never = lanes["github-ci-release-a"], lanes["github-ci-release-b"], lanes["github-ci-release-c"]
        self.assertEqual((failed["tone"], failed["status"], failed["idle"]), ("danger", "Idle", "idle since Dec 1"))
        self.assertEqual([run["initial"] for run in passed["runs"]], ["failure", "success"])
        self.assertEqual((passed["tone"], passed["status"]), ("success", "Idle"))
        self.assertEqual((never["tone"], never["idle"]), ("none", "No evaluated builds in the last 7 days"))

    def test_runs_keep_the_latest_ten_oldest_first(self):
        outcomes = ["failure"] * 3 + ["success"] * 9
        lanes = self.statuses(_report([_lane("github-ci-main", "GitHub CI — main", _period(9, 3), _period(9, 3), outcomes)]))

        runs = lanes["github-ci-main"]["runs"]
        self.assertEqual([run["initial"] for run in runs], ["failure"] + ["success"] * 9)
        self.assertEqual(runs[-1]["at"], "2026-12-01T10:00:00Z")

    def test_lane_with_builds_still_running_is_not_idle(self):
        lanes = self.statuses(_report([
            _lane("github-ci-main", "GitHub CI — main", _period(0, 0), _period(5, 0), ["failure"], has_current_builds=True),
        ]))

        self.assertIsNone(lanes["github-ci-main"]["idle"])
        self.assertNotEqual(lanes["github-ci-main"]["status"], "Idle")

    def test_pr_ci_reports_first_try_rate_against_its_target(self):
        report = _report([], lower=[_lane("github-outerloop-main", "GitHub outerloop — main", _period(0, 7), _period(0, 7))],
                         pr_current=_pr_stats(80, 20, 95), pr_prior=_pr_stats(20, 80, 90))
        lanes = self.statuses(report)

        pr, outerloop = lanes["github-pr-ci"], lanes["github-outerloop-main"]
        self.assertEqual((pr["group"], pr["tone"], pr["priorTone"], pr["target"], pr["afterReruns"]),
                         ("PR CI", "success", "danger", 70, 95))
        self.assertEqual((pr["current"]["passed"], pr["current"]["evaluated"]), (80, 100))
        self.assertEqual((pr["last48h"]["passed"], pr["last48h"]["failed"], pr["last48h"]["rate"]), (80, 20, 80.0))
        self.assertEqual((pr["greenFrom"], pr["orangeFrom"], pr["runs"]), (52.5, 35.0, []))
        self.assertEqual((outerloop["group"], outerloop["tone"], outerloop["status"]),
                         ("Scheduled and outerloop", "danger", "Still red"))


class LanePageTests(unittest.TestCase):
    # A trimmed report from a real collection: one delivery lane plus PR CI.
    REPORT = json.loads((Path(__file__).parent / "testdata" / "lane-report.json").read_text(encoding="utf-8"))

    def test_lane_page_shows_only_that_lane_card(self):
        html = pages.render_lane_html(self.REPORT, "github-ci-main")

        self.assertIn('id="lane-github-ci-main"', html)
        self.assertEqual(html.count("<svg"), 1)
        self.assertNotIn('class="ci-tabs"', html)
        self.assertNotIn('id="lane-pr"', html)

    def test_pr_ci_page_shows_the_pr_section(self):
        html = pages.render_lane_html(self.REPORT, "github-pr-ci")

        self.assertIn('id="lane-pr"', html)
        self.assertNotIn('id="lane-github-ci-main"', html)

    def test_pr_ci_legend_does_not_count_cancelled_reruns_as_still_failing(self):
        html = pages.render_lane_html(self.REPORT, "github-pr-ci")

        self.assertIn("not recovered (daily share)", html)

    def test_lane_status_preserves_days_with_missing_coverage(self):
        report = copy.deepcopy(self.REPORT)
        lane = report["delivery"]["github-actions"][0]
        missing = lane["daily"][-1]
        missing["outcome"] = None

        status = next(row for row in pages.lane_statuses(report) if row["id"] == lane["id"])

        self.assertEqual(status["daily"][-1], {"date": missing["date"], "passed": None, "failed": None,
                                              "partial": missing["partial"]})

    def test_unknown_lane_is_an_error(self):
        with self.assertRaises(KeyError):
            pages.render_lane_html(self.REPORT, "github-ci-release-missing")

    def test_cross_year_date_labels_do_not_overlap_and_keep_the_last_date(self):
        start = dt.date(2026, 12, 20)
        dates = [(start + dt.timedelta(days=offset)).isoformat() for offset in range(21)]

        axis = "".join(pages._date_axis(dates, [dates[-1]]))

        ticks = [(float(x), label) for x, label in
                 re.findall(r'<text x="([\d.]+)"[^>]*class="date-tick">([^<]+)</text>', axis)]
        self.assertEqual(ticks[-1][1], "Jan 9, 2027*")
        for (left_x, left), (right_x, right) in zip(ticks, ticks[1:]):
            # Centered labels: half of each label's estimated width must fit between centers.
            needed = (len(left) + len(right)) / 2 * pages._TICK_CHAR_WIDTH
            self.assertGreater(right_x - left_x, needed, (left, right))


class UsableCacheTests(unittest.TestCase):
    NOW = dt.datetime(2026, 12, 14, 17, 0, tzinfo=dt.timezone.utc)
    CONFIG = {"lanes": ["github-ci-main"]}

    def payload(self, **overrides):
        payload = {"now": "2026-12-14T16:00:00Z", "state": {"identity": "other"},
                   "public": {"config": self.CONFIG, "collection": {"complete": True}}}
        payload.update(overrides)
        return payload

    def test_rejects_snapshots_that_cannot_seed_this_configuration(self):
        cases = {
            "wrong shape": {"now": "2026-12-14T16:00:00Z"},
            "collected in the future": self.payload(now="2026-12-15T00:00:00Z"),
            "different non-lane configuration": self.payload(
                public={"config": {"lanes": ["github-ci-main"], "rolling_window_days": 14},
                        "collection": {"complete": True}}),
            "incomplete collection": self.payload(public={"config": self.CONFIG, "collection": {"complete": False}}),
            "different source identity": self.payload(),
            "not an object": [],
        }
        for name, payload in cases.items():
            with self.subTest(name):
                self.assertFalse(run._usable(payload, self.CONFIG, self.NOW))


class RepositoryTests(unittest.TestCase):
    def setUp(self):
        self.base = health.load_rolling_config_from_prompt(health.rolling_prompt_path())
        self.addCleanup(health.configure_repository, {})

    def other_repository(self):
        # A repository with only its own main lane and PR workflow: no Aspire lane ids.
        config = json.loads(json.dumps(self.base))
        config["repository"] = "dotnet/aspire-samples"
        config["lanes"] = [{"id": "samples-ci-main", "provider": "github-actions", "workflow": "ci.yml",
                            "event": "push", "branch": "main", "label": "Samples CI — main"}]
        config["primary_lane"] = config["diagnostics_lane"] = "samples-ci-main"
        return config

    def test_configuration_without_repository_describes_microsoft_aspire(self):
        self.assertNotIn("repository", self.base)
        self.assertEqual(health.repository_of(self.base), "microsoft/aspire")
        self.assertEqual(run._dataset("microsoft/aspire"), "aspire-team-ci-health")

    def test_other_repository_gets_its_own_cache_and_links(self):
        config = self.other_repository()

        self.assertEqual(health.configure_repository(config), "dotnet/aspire-samples")
        self.assertEqual(run._dataset("dotnet/aspire-samples"), "aspire-team-ci-health--dotnet--aspire-samples")
        self.assertEqual(health._rolling_lane_url(config["lanes"][0]),
                         "https://github.com/dotnet/aspire-samples/actions/workflows/ci.yml"
                         "?query=event%3Apush+branch%3Amain")

    def test_direct_collection_uses_the_repository_in_its_configuration(self):
        config = self.other_repository()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            prompt = root / "config.json"
            prompt.write_text(json.dumps(config), encoding="utf-8")

            def verify_repository(*args, **kwargs):
                self.assertEqual(health.github_repository(), "dotnet/aspire-samples")
                return "actual"

            # Stop at the execution-bundle gate before collection sends any provider requests.
            with patch.object(health, "_rolling_execution_source", side_effect=verify_repository), \
                    self.assertRaisesRegex(ValueError, "execution bundle changed"):
                health.collect_rolling_report(prompt, root, "2026-12-14T12:00:00Z", None,
                                              "chart.png", "data.json", expected_source="expected")

    def test_repository_with_punctuation_can_round_trip_its_cache(self):
        dataset = run._dataset("Example/My_repo.Name")
        identity = {"repository": "Example/My_repo.Name"}
        with tempfile.TemporaryDirectory() as directory:
            store = SharedJsonStore(directory)
            store.write(dataset, identity, {"example": True}, expected_digest=None)
            self.assertEqual(store.read(dataset, identity)["payload"], {"example": True})

    def test_prune_keeps_current_canvas_report_and_ignores_unrelated_siblings(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            current = root / "20261210T000000Z-team-canvas"
            latest = root / "20261214T000000Z-team-canvas"
            older = root / "20261213T000000Z-team-canvas"
            unrelated = root / "backup-team-canvas"
            standalone = root / "standalone"
            for path in (current, latest, older, unrelated, standalone):
                path.mkdir()

            run._prune(standalone, keep=2)
            self.assertTrue(older.is_dir())
            run._prune(current, keep=2)

            self.assertEqual(set(root.iterdir()), {current, latest, unrelated, standalone})

    def test_other_repository_report_passes_validation(self):
        # Without explicit diagnostics lanes, failure evidence comes from diagnostics_lane in
        # both computation and validation.
        config = self.other_repository()
        config["lanes"].append({
            "id": "samples-validation-main", "provider": "azure-devops", "organization": "example",
            "project": "CI Tools", "definition_id": 99, "branch": "refs/heads/main", "label": "Release validation",
        })
        health.configure_repository(config)
        with tempfile.TemporaryDirectory() as directory:
            directory = Path(directory)
            (directory / "config.json").write_text(json.dumps(config))
            (directory / "runs.json").write_text("[]")
            (directory / "diagnostics.json").write_text("{}")
            data = health.compute_rolling_health(
                directory / "runs.json", directory / "diagnostics.json", "2026-12-14T12:00:00Z",
                config_path=directory / "config.json", allow_empty=True)

        self.assertEqual(list(data["failure_evidence_lanes"]), ["samples-ci-main"])
        body = health.render_rolling_body(data, "rolling-health.png", "rolling-health-public.json")
        health.validate_rolling_body(body, data)
        self.assertIn("https://dev.azure.com/example/CI%20Tools/_build?definitionId=99", body)

    def test_invalid_repository_is_rejected(self):
        config = self.other_repository()
        config["repository"] = "not a repository"
        with self.assertRaisesRegex(ValueError, "owner/name"):
            health.validate_rolling_config(config)

    def test_short_retention_preserves_prior_totals_and_chart(self):
        config = {**self.other_repository(), "history_retention_days": 7}
        now = "2026-12-14T12:00:00Z"
        prior_run = {"id": 1, "lane_id": config["primary_lane"], "counted": True,
                     "created_at": "2026-12-07T12:00:00Z", "initial_conclusion": "success"}
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "config.json").write_text(json.dumps(config))
            (root / "runs.json").write_text(json.dumps([prior_run]))
            (root / "diagnostics.json").write_text("{}")
            data = health.compute_rolling_health(
                root / "runs.json", root / "diagnostics.json", now, config_path=root / "config.json")

        self.assertEqual(data["lanes"][config["primary_lane"]]["prior"], [1, 1])
        self.assertEqual([row["date"] for row in data["chart"]], health._rolling_dates(now, 21))
        self.assertEqual(data["chart"][0]["rolling_passed"], 0)

    def test_repository_without_release_templates_gets_no_release_lanes(self):
        config = self.other_repository()
        now = "2026-12-14T12:00:00Z"
        dates = health._rolling_dates(now, health._rolling_source_retention_days(config))
        discovery = {"status": "complete", "start": dates[0], "through": now,
                     "github-actions": [], "azure-devops": []}

        resolved = health.resolve_rolling_config(config, discovery, now)

        self.assertEqual([lane["id"] for lane in resolved["lanes"]], ["samples-ci-main"])
        with self.assertRaisesRegex(ValueError, "without a github-ci-main lane"):
            health.resolve_rolling_config(config, {**discovery, "github-actions": ["release/1.0"]}, now)

    def test_non_default_configuration_must_live_under_repos(self):
        with self.assertRaisesRegex(ValueError, "outside the execution bundle"):
            health.rolling_bundle_source(Path(__file__))


class LaneCacheTests(unittest.TestCase):
    """Lanes are cached independently: changing one lane must not recollect the others."""
    NOW = "2026-12-14T12:00:00Z"

    def setUp(self):
        base = health.load_rolling_config_from_prompt(health.rolling_prompt_path())
        self.lanes = {lane["id"]: lane for lane in base["lanes"]}
        self.base = {key: value for key, value in base.items() if key != "lanes"}
        self.full = health._rolling_dates(self.NOW, health._rolling_source_retention_days(base))

    def config(self, *lane_ids, **changes):
        lanes = [{**self.lanes[lane_id], **changes.get(lane_id, {})} for lane_id in lane_ids]
        return health.validate_rolling_config({**self.base, "lanes": lanes})

    def record(self, lane_id, day, number):
        return {"identity": f"{lane_id}:{number}", "lane_id": lane_id, "id": number,
                "created_at": day + "T08:00:00Z", "counted": True, "initial_conclusion": "success"}

    def collected(self, config):
        """A freshly bootstrapped state with one run per lane on the oldest and newest dates."""
        records = [self.record(lane["id"], day, index)
                   for index, (lane, day) in enumerate(
                       (lane, day) for lane in config["lanes"] for day in (self.full[0], self.full[-1]))]
        return health.merge_rolling_source_state(
            None, records, config, self.NOW, self.full, "bootstrap", refreshed_pr_records=[],
            pr_refresh_dates=self.full)

    def test_added_lane_collects_full_history_while_existing_lanes_stay_incremental(self):
        state = self.collected(self.config("github-ci-main", "azdo-internal-main"))

        refresh = health.select_rolling_refresh(
            self.config("github-ci-main", "azdo-internal-main", "github-deployment-tests-main"),
            self.NOW, state)

        self.assertEqual(refresh["mode"], "incremental")
        self.assertEqual(refresh["selection"]["full_history_lanes"], ["github-deployment-tests-main"])
        self.assertEqual(refresh["lane_dates"]["github-deployment-tests-main"], self.full)
        self.assertEqual(refresh["lane_dates"]["github-ci-main"], self.full[-3:])
        self.assertEqual(refresh["lane_dates"]["azdo-internal-main"], self.full[-3:])
        self.assertEqual(refresh["pr_dates"], self.full[-3:])

    def test_weekly_recheck_relists_only_recent_days_and_keeps_older_records(self):
        config = self.config("github-ci-main", "azdo-internal-main")
        state = self.collected(config)
        state["last_full_reconciliation"] = self.full[-1 - health.ROLLING_RECHECK_INTERVAL_DAYS]
        for lane in state["lane_coverage"].values():
            lane["last_full"] = state["last_full_reconciliation"]
        recheck = self.full[-(health.ROLLING_RECHECK_DAYS + health.ROLLING_RECHECK_INTERVAL_DAYS + 1):]

        refresh = health.select_rolling_refresh(config, self.NOW, state)

        self.assertEqual(refresh["mode"], "weekly-recheck")
        self.assertEqual(refresh["lane_dates"]["github-ci-main"], recheck)
        self.assertEqual(refresh["pr_dates"], recheck)
        merged = health.merge_rolling_source_state(
            state, [], config, self.NOW, refresh["lane_dates"], refresh["mode"],
            refreshed_pr_records=[], pr_refresh_dates=refresh["pr_dates"])
        oldest = sorted(record["identity"] for record in merged["records"]
                        if record["created_at"].startswith(self.full[0]))
        self.assertEqual(oldest, ["azdo-internal-main:2", "github-ci-main:0"])
        self.assertEqual(merged["last_full_reconciliation"], self.full[-1])
        self.assertEqual(
            health.select_rolling_refresh(config, self.NOW, merged)["lane_dates"]["github-ci-main"],
            self.full[-3:])

    def test_incremental_refresh_reopens_partial_days_after_the_overlap(self):
        github, azure = "github-ci-main", "azdo-internal-main"
        config = self.config(github, azure)
        pr = config["pr_ci"]["id"]
        partial, complete = self.full[-5:-3]
        for layout in (None, "lane_coverage", "seed_lane_coverage"):
            with self.subTest(layout=layout):
                state = self.collected(config)
                state["date_observed_at"][partial] = partial + "T23:59:59Z"
                coverage = state.pop("lane_coverage")
                if layout:
                    for lane in (github, pr):
                        coverage[lane]["date_observed_at"][partial] = partial + "T23:59:59Z"
                    coverage[azure]["date_observed_at"][partial] = complete + "T00:00:00Z"
                    state[layout] = coverage

                refresh = health.select_rolling_refresh(config, self.NOW, state)

                expected = [partial, *self.full[-3:]]
                self.assertEqual(refresh["lane_dates"][github], expected)
                self.assertEqual(refresh["lane_dates"][azure], self.full[-3:] if layout else expected)
                self.assertEqual(refresh["pr_dates"], expected)

    def test_lane_whose_identity_changed_is_recollected(self):
        state = self.collected(self.config("github-ci-main", "github-deployment-tests-main"))

        refresh = health.select_rolling_refresh(
            self.config("github-ci-main", "github-deployment-tests-main",
                        **{"github-deployment-tests-main": {"event": "workflow_dispatch"}}),
            self.NOW, state)

        self.assertEqual(refresh["selection"]["full_history_lanes"], ["github-deployment-tests-main"])
        self.assertEqual(refresh["lane_dates"]["github-ci-main"], self.full[-3:])

    def test_merge_keeps_unchanged_lanes_adds_new_lanes_and_drops_removed_ones(self):
        state = self.collected(self.config("github-ci-main", "azdo-internal-main"))
        config = self.config("github-ci-main", "github-deployment-tests-main")
        refresh = health.select_rolling_refresh(config, self.NOW, state)
        fetched = [self.record("github-ci-main", self.full[-1], 1),
                   self.record("github-deployment-tests-main", self.full[0], 101)]

        merged = health.merge_rolling_source_state(
            state, fetched, config, "2026-12-14T13:00:00Z", refresh["lane_dates"], refresh["mode"],
            refreshed_pr_records=[], pr_refresh_dates=refresh["pr_dates"])

        self.assertEqual(sorted(record["identity"] for record in merged["records"]),
                         ["github-ci-main:0", "github-ci-main:1", "github-deployment-tests-main:101"])
        self.assertEqual(merged["complete_dates"], self.full)
        health._validate_rolling_source_state(merged, config)
        # Only the dates every lane refreshed are restamped; the new lane's older dates keep
        # the other lanes' original observation time.
        restamped = sorted(day for day, at in merged["date_observed_at"].items()
                           if at != state["date_observed_at"].get(day))
        self.assertEqual(restamped, self.full[-3:])

    def test_azure_partial_success_is_green_for_fresh_and_cached_builds(self):
        config = self.config("github-ci-main", "azdo-internal-main",
                             **{"azdo-internal-main": {"organization": "example", "project": "CI Tools"}})
        lane_id = "azdo-internal-main"
        day = self.full[-4]
        fresh = health._project_azdo_build({
            "id": 10, "sourceBranch": "refs/heads/main", "queueTime": day + "T08:00:00Z",
            "status": "completed", "result": "partiallySucceeded",
        })
        self.assertEqual(fresh["initial_conclusion"], "success")
        self.assertEqual(fresh["provider_result"], "partiallySucceeded")
        legacy = {**fresh, "lane_id": lane_id, "initial_conclusion": "failure", "final_conclusion": "failure"}
        legacy.pop("outcome_policy_version")
        state = self.collected(config)
        state["records"].append(legacy)
        refresh = health.select_rolling_refresh(config, self.NOW, state)
        self.assertEqual(refresh["selection"]["full_history_lanes"], [])
        merged = health.merge_rolling_source_state(
            state, [], config, self.NOW, refresh["lane_dates"], refresh["mode"],
            pr_refresh_dates=refresh["pr_dates"])
        migrated = next(record for record in merged["records"] if record["id"] == 10)
        self.assertEqual((migrated["initial_conclusion"], migrated["final_conclusion"]), ("success", "success"))
        self.assertEqual(migrated["outcome_policy_version"], health.ROLLING_AZDO_OUTCOME_POLICY_VERSION)
        self.assertEqual(merged["evidence"], state["evidence"])

        # Synthetic cache records lack the provider fields needed to render a run card.
        report = pages.build_report({"now": self.NOW, "config": config}, {**merged, "records": [migrated]},
                                    rendered_at=self.NOW)
        lanes = {lane["id"]: lane for lane in pages.lane_statuses(report)}
        self.assertTrue(lanes[lane_id]["critical"])
        self.assertFalse(lanes["github-pr-ci"]["critical"])
        self.assertEqual((lanes[lane_id]["current"]["passed"], lanes[lane_id]["tone"]), (1, "success"))
        card = pages.render_lane_html(report, lane_id)
        self.assertIn('<span class="pass-text">✓ partially succeeded</span>', card)
        self.assertIn("https://dev.azure.com/example/CI%20Tools/_build/results?buildId=10", card)

        legacy.pop("provider_result")
        refresh = health.select_rolling_refresh(config, self.NOW, state)
        self.assertEqual(refresh["selection"]["full_history_lanes"], [lane_id])
        self.assertEqual(refresh["lane_dates"]["github-ci-main"], self.full[-3:])

    def test_report_gate_requires_the_comparison_dates_in_every_delivery_lane(self):
        config = self.config("github-ci-main", "azdo-internal-main")
        state = self.collected(config)
        state["records"] = []
        html = '<html><main data-ci-view="overview"></main></html>'

        def report():
            return pages.build_report({"now": self.NOW, "config": config}, state, rendered_at=self.NOW)

        self.assertEqual(run._gates(report(), html)["checks"]["date_coverage"], "passed")
        state["lane_coverage"]["github-ci-main"]["dates"] = self.full[:-1]
        for lanes in (config["lanes"], list(reversed(config["lanes"]))):
            config["lanes"] = lanes
            incomplete = report()
            self.assertNotIn(self.full[-1], incomplete["covered_dates"])
            self.assertEqual(run._gates(incomplete, html)["checks"]["date_coverage"], "failed")

    def test_pr_fast_success_is_excluded_only_when_configured(self):
        config = self.config("github-ci-main", "github-daily-smoke-main")
        record = {
            "lane_id": "github-pr-ci", "id": 10, "source": "github", "created_at": self.NOW,
            "initial_started_at": "2026-12-14T12:01:00Z", "initial_completed_at": "2026-12-14T12:03:00Z",
            "initial_conclusion": "success", "final_conclusion": "success", "final_status": "completed",
        }
        for skip_minutes, expected in ((5, 0), (None, 1), (2, 1)):
            with self.subTest(skip_minutes=skip_minutes):
                pr = {key: value for key, value in config["pr_ci"].items() if key != "skip_success_under_minutes"}
                if skip_minutes is not None:
                    pr["skip_success_under_minutes"] = skip_minutes
                active = {**config, "pr_ci": pr}
                summary = health.build_pr_ci_summary([record], active, self.NOW)
                self.assertEqual(summary["current"]["evaluated"], expected)
                report = pages.build_report({"now": self.NOW, "config": active},
                                            {"records": [], "pr_ci_records": [record], "complete_dates": self.full,
                                             "pr_ci_complete_dates": self.full}, rendered_at=self.NOW)
                self.assertEqual(report["pr_ci"]["current"]["evaluated"], expected)
                lanes = {lane["id"]: lane for lane in pages.lane_statuses(report)}
                self.assertFalse(lanes["github-daily-smoke-main"]["critical"])


if __name__ == "__main__":
    unittest.main()
