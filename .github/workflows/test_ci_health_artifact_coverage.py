import json
import tempfile
import unittest
from pathlib import Path

from ci_health_artifact_coverage import (
    build_marker,
    expected_sources_for_attempt,
    expected_sources_from_matrix,
    stage_reports,
)


class ArtifactCoverageTests(unittest.TestCase):
    @staticmethod
    def write_metadata(directory, name, attempt=1):
        (directory / "test-artifact-metadata.json").write_text(json.dumps(
            {"runId": "1", "runAttempt": attempt, "artifactName": name}), encoding="utf-8")

    def test_rerun_only_stages_reports_proven_to_belong_to_it(self):
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            directories = {os_name: root / os_name for os_name in
                           ("ubuntu-latest", "windows-latest", "macos-latest")}
            current = "logs-Current-ubuntu-latest"
            old = "logs-Old-ubuntu-latest"
            unknown = "logs-Unknown-ubuntu-latest"
            inventory = {current: 10, old: 11, unknown: 12}
            for name, attempt in ((current, 2), (old, 1), (unknown, None)):
                source = directories["ubuntu-latest"] / name
                source.mkdir(parents=True)
                (source / "report.trx").write_text("<TestRun/>", encoding="utf-8")
                if attempt is not None:
                    self.write_metadata(source, name, attempt)

            marker = build_marker(inventory, inventory, dict.fromkeys(directories, "success"),
                                  directories, list(inventory), 1, 2)
            (root / "ci-health-aggregate.json").write_text(json.dumps(marker), encoding="utf-8")
            destination = root / "staged"
            stage_reports(root, destination)

            self.assertEqual({current: True, old: False, unknown: False},
                             {source["name"]: source["covered"] for source in marker["sources"]})
            self.assertEqual([f"ubuntu-latest/{current}/report.trx"],
                             [path.relative_to(destination).as_posix() for path in destination.rglob("*.trx")])

    def test_successful_zero_match_download_still_records_selected_source(self):
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            matrix_path = root / "matrix.json"
            matrix_path.write_text(json.dumps({
                "include": [
                    {"shortname": "Hosting", "runs-on": "ubuntu-latest"},
                    {"shortname": "Dashboard", "runs-on": "windows-latest"},
                ]
            }), encoding="utf-8")
            manifest = expected_sources_from_matrix(matrix_path)
            expected_sources = expected_sources_for_attempt(manifest, [
                {"name": "Tests / Hosting (ubuntu-latest)", "steps": [{"name": "Upload logs, and test results"}]},
                {"name": "Tests / Dashboard (windows-latest)", "steps": [{"name": "Upload logs, and test results"}]},
            ], 1)
            linux_results = root / "ubuntu-latest"
            linux_results.mkdir()
            self.write_metadata(linux_results, "logs-Hosting-ubuntu-latest")
            (linux_results / "report.trx").write_text("<TestRun/>", encoding="utf-8")
            outcomes = {os_name: "success" for os_name in
                        ("ubuntu-latest", "windows-latest", "macos-latest")}

            marker = build_marker(
                {"logs-Hosting-ubuntu-latest": 10},
                {"logs-Hosting-ubuntu-latest": 10},
                outcomes,
                {
                    "ubuntu-latest": linux_results,
                    "windows-latest": root / "windows-latest",
                    "macos-latest": root / "macos-latest",
                },
                expected_sources,
                1,
                1,
            )

            self.assertIsNotNone(expected_sources)
            self.assertEqual("success", marker["downloads"]["windows-latest"])
            self.assertEqual(
                ["logs-Dashboard-windows-latest", "logs-Hosting-ubuntu-latest"],
                marker["expected_sources"],
            )
            self.assertEqual(
                [{"id": 10, "name": "logs-Hosting-ubuntu-latest", "covered": True}],
                marker["sources"],
            )

    def test_unselected_os_is_not_expected_to_upload_a_test_artifact(self):
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            matrix_path = root / "matrix.json"
            matrix_path.write_text(json.dumps({
                "include": [{"shortname": "Hosting", "runs-on": "ubuntu-latest"}]
            }), encoding="utf-8")

            self.assertEqual(
                ["logs-Hosting-ubuntu-latest"],
                expected_sources_for_attempt(
                    expected_sources_from_matrix(matrix_path),
                    [{"name": "Tests / Hosting (ubuntu-latest)", "steps": []}],
                    1,
                ),
            )

    def test_malformed_trx_prevents_coverage_and_is_preserved_for_the_collector(self):
        for contents in ("", "<Test", "<TestRun><Results/>"):
            with self.subTest(contents=contents), tempfile.TemporaryDirectory() as temporary_directory:
                root = Path(temporary_directory)
                directories = {os_name: root / os_name for os_name in
                               ("ubuntu-latest", "windows-latest", "macos-latest")}
                source = directories["ubuntu-latest"]
                source.mkdir()
                self.write_metadata(source, "logs-Hosting-ubuntu-latest")
                (source / "valid.trx").write_text("<TestRun/>", encoding="utf-8")
                (source / "broken.TRX").write_text(contents, encoding="utf-8")
                inventory = {"logs-Hosting-ubuntu-latest": 10}
                marker = build_marker(inventory, inventory, dict.fromkeys(directories, "success"),
                                      directories, list(inventory), 1, 1)
                (root / "ci-health-aggregate.json").write_text(json.dumps(marker), encoding="utf-8")

                destination = root / "staged"
                stage_reports(root, destination)

                self.assertEqual([{"id": 10, "name": "logs-Hosting-ubuntu-latest", "covered": False}],
                                 marker["sources"])
                self.assertEqual(contents, (destination / "ubuntu-latest" / "broken.TRX").read_text(encoding="utf-8"))

    def test_only_recognizable_damaged_xml_prevents_coverage(self):
        for contents, encoding, is_report in (
            ("<testsuite", "utf-8", True),
            ("<?xml version='1.0'?><!-- runner output --><j:testsuites xmlns:j=", "utf-16", True),
            ("<!-- <testsuite> --><settings", "utf-8", False),
            ("<testsuiteSettings", "utf-8", False),
            (" " * (4096 - len("<testsuite")) + "<testsuiteSettings", "utf-8", False),
        ):
            with self.subTest(contents=contents), tempfile.TemporaryDirectory() as temporary_directory:
                root = Path(temporary_directory)
                directories = {os_name: root / os_name for os_name in
                               ("ubuntu-latest", "windows-latest", "macos-latest")}
                source = directories["ubuntu-latest"]
                source.mkdir()
                name = "logs-Hosting-ubuntu-latest"
                self.write_metadata(source, name)
                (source / "valid.trx").write_text("<TestRun/>", encoding="utf-8")
                xml = source / "extra.xml"
                xml.write_text(contents, encoding=encoding)
                inventory = {name: 10}
                marker = build_marker(inventory, inventory, dict.fromkeys(directories, "success"),
                                      directories, [name], 1, 1)
                (root / "ci-health-aggregate.json").write_text(json.dumps(marker), encoding="utf-8")
                destination = root / "staged"
                stage_reports(root, destination)

                self.assertEqual([{"id": 10, "name": name, "covered": not is_report}], marker["sources"])
                expected_reports = ["valid.trx", "extra.xml"] if is_report else ["valid.trx"]
                self.assertCountEqual(expected_reports, [path.name for path in (destination / source.name).iterdir()])

    def test_selective_rerun_expects_only_jobs_in_the_current_attempt(self):
        manifest = [
            {"name": "logs-Hosting-ubuntu-latest", "job_name": "Hosting (ubuntu-latest)"},
            {"name": "logs-Dashboard-windows-latest", "job_name": "Dashboard (windows-latest)"},
        ]

        self.assertEqual(
            ["logs-Hosting-ubuntu-latest"],
            expected_sources_for_attempt(
                manifest,
                [{"name": "Tests / Hosting (ubuntu-latest)", "steps": []}],
                2,
            ),
        )

    def test_incomplete_first_attempt_job_inventory_is_unknown(self):
        manifest = [
            {"name": "logs-Hosting-ubuntu-latest", "job_name": "Hosting (ubuntu-latest)"},
            {"name": "logs-Dashboard-windows-latest", "job_name": "Dashboard (windows-latest)"},
        ]

        self.assertIsNone(expected_sources_for_attempt(
            manifest,
            [{"name": "Tests / Hosting (ubuntu-latest)", "steps": []}],
            1,
        ))

    def test_matrix_preserves_specialized_runner_names(self):
        with tempfile.TemporaryDirectory() as temporary_directory:
            matrix_path = Path(temporary_directory) / "matrix.json"
            matrix_path.write_text(json.dumps({
                "include": [{"shortname": "Browsers", "runs-on": "8-core-ubuntu-latest"}]
            }), encoding="utf-8")

            self.assertEqual(
                [{"name": "logs-Browsers-8-core-ubuntu-latest", "job_name": "Browsers (8-core-ubuntu-latest)"}],
                expected_sources_from_matrix(matrix_path),
            )

    def test_unmatched_current_attempt_test_job_makes_inventory_unknown(self):
        manifest = [{"name": "logs-Hosting-ubuntu-latest", "job_name": "Hosting (ubuntu-latest)"}]

        with self.assertRaises(ValueError):
            expected_sources_for_attempt(
                manifest,
                [{"name": "Tests / Unknown (ubuntu-latest)",
                  "steps": [{"name": "Upload logs, and test results"}]}],
                2,
            )

    def test_stage_reports_filters_unrelated_xml_and_preserves_duplicate_trx_paths(self):
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            source = root / "testresults"
            os_root = source / "ubuntu-latest"
            first = os_root / "logs-a-ubuntu-latest" / "testresults" / "results.trx"
            second = os_root / "logs-b-ubuntu-latest" / "testresults" / "results.trx"
            junit = os_root / "logs-c-ubuntu-latest" / "testresults" / "junit.xml"
            unrelated = junit.with_name("settings.xml")
            for path in (first, second, junit, unrelated):
                path.parent.mkdir(parents=True, exist_ok=True)
                self.write_metadata(path.parent.parent, path.parent.parent.name)
            first.write_text("<TestRun/>", encoding="utf-8")
            second.write_text("<TestRun id=\"second\"/>", encoding="utf-8")
            junit.write_text("<testsuites><testsuite/></testsuites>", encoding="utf-8")
            unrelated.write_text("<settings/>", encoding="utf-8")
            # Inventory failure leaves no sources in the marker but staging can still
            # include reports that carry matching metadata.
            (source / "ci-health-aggregate.json").write_text(
                '{"run_id":1,"attempt":1,"sources":[]}', encoding="utf-8")
            destination = root / "staged"

            stage_reports(source, destination)

            self.assertEqual(
                [
                    "ci-health-aggregate.json",
                    "ubuntu-latest/logs-a-ubuntu-latest/testresults/results.trx",
                    "ubuntu-latest/logs-b-ubuntu-latest/testresults/results.trx",
                    "ubuntu-latest/logs-c-ubuntu-latest/testresults/junit.xml",
                ],
                sorted(path.relative_to(destination).as_posix() for path in destination.rglob("*") if path.is_file()),
            )
            self.assertEqual("<TestRun id=\"second\"/>",
                             (destination / second.relative_to(source)).read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
