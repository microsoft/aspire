import os
import subprocess
import sys
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("validate_runner_matrix.py")


def run_validation(runners_per_os, target_oses):
    env = os.environ.copy()
    env["RUNNERS_PER_OS"] = str(runners_per_os)
    env["TARGET_OSES"] = target_oses
    return subprocess.run(
        [sys.executable, str(SCRIPT)],
        check=False,
        capture_output=True,
        text=True,
        env=env,
    )


class RunnerMatrixValidationTests(unittest.TestCase):
    def test_accepts_matrix_at_job_limit(self):
        result = run_validation(256, "ubuntu-latest")

        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_rejects_runner_count_over_per_os_limit(self):
        result = run_validation(257, "ubuntu-latest")

        self.assertEqual(1, result.returncode)
        self.assertIn("RUNNERS_PER_OS must not exceed 256", result.stdout)

    def test_rejects_runner_count_that_overflows_windows_int(self):
        result = run_validation(2147483648, "ubuntu-latest")

        self.assertEqual(1, result.returncode)
        self.assertIn("RUNNERS_PER_OS must not exceed 256", result.stdout)

    def test_rejects_matrix_over_job_limit(self):
        result = run_validation(129, "ubuntu-latest,windows-latest")

        self.assertEqual(1, result.returncode)
        self.assertIn("cannot contain more than 256 jobs", result.stdout)

    def test_counts_each_selected_os(self):
        result = run_validation(86, "ubuntu-latest,windows-latest,macos-latest")

        self.assertEqual(1, result.returncode)
        self.assertIn("cannot contain more than 256 jobs", result.stdout)

    def test_accepts_multiple_os_at_job_limit(self):
        result = run_validation(128, "ubuntu-latest,windows-latest")

        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_rejects_non_positive_runner_count(self):
        result = run_validation(0, "ubuntu-latest")

        self.assertEqual(1, result.returncode)
        self.assertIn("RUNNERS_PER_OS must be a positive integer", result.stdout)


if __name__ == "__main__":
    unittest.main()
