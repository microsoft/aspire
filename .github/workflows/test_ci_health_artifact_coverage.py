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
                (source / "valid.trx").write_text("<TestRun/>", encoding="utf-8")
                (source / "broken.TRX").write_text(contents, encoding="utf-8")
                inventory = {"logs-Hosting-ubuntu-latest": 10}
                marker = build_marker(inventory, inventory, dict.fromkeys(directories, "success"),
                                      directories, list(inventory), 1, 1)
                (source / "ci-health-aggregate.json").write_text(json.dumps(marker), encoding="utf-8")

                destination = root / "staged"
                stage_reports(source, destination)

                self.assertEqual([{"id": 10, "name": "logs-Hosting-ubuntu-latest", "covered": False}],
                                 marker["sources"])
                self.assertEqual(contents, (destination / "broken.TRX").read_text(encoding="utf-8"))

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
            first = source / "job-a" / "testresults" / "results.trx"
            second = source / "job-b" / "testresults" / "results.trx"
            junit = source / "job-c" / "testresults" / "junit.xml"
            unrelated = source / "job-c" / "testresults" / "settings.xml"
            for path in (first, second, junit, unrelated):
                path.parent.mkdir(parents=True, exist_ok=True)
            first.write_text("<TestRun/>", encoding="utf-8")
            second.write_text("<TestRun id=\"second\"/>", encoding="utf-8")
            junit.write_text("<testsuites><testsuite/></testsuites>", encoding="utf-8")
            unrelated.write_text("<settings/>", encoding="utf-8")
            (source / "ci-health-aggregate.json").write_text("{}", encoding="utf-8")
            destination = root / "staged"

            stage_reports(source, destination)

            self.assertEqual(
                [
                    "ci-health-aggregate.json",
                    "job-a/testresults/results.trx",
                    "job-b/testresults/results.trx",
                    "job-c/testresults/junit.xml",
                ],
                sorted(path.relative_to(destination).as_posix() for path in destination.rglob("*") if path.is_file()),
            )
            self.assertEqual("<TestRun id=\"second\"/>",
                             (destination / "job-b/testresults/results.trx").read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
