import os
import subprocess
import sys
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("validate_runner_matrix.py")


def run_validation(runners_per_os, target_oses, iterations_per_runner=3):
    env = os.environ.copy()
    env["RUNNERS_PER_OS"] = str(runners_per_os)
    env["TARGET_OSES"] = target_oses
    env["ITERATIONS_PER_RUNNER"] = str(iterations_per_runner)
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

    def test_accepts_maximum_iterations_per_runner(self):
        result = run_validation(1, "ubuntu-latest", 100)

        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_rejects_iterations_per_runner_above_maximum(self):
        result = run_validation(1, "ubuntu-latest", 101)

        self.assertEqual(1, result.returncode)
        self.assertIn("ITERATIONS_PER_RUNNER must not exceed 100", result.stdout)

    def test_rejects_iterations_per_runner_that_overflows_windows_int(self):
        result = run_validation(1, "ubuntu-latest", 2147483648)

        self.assertEqual(1, result.returncode)
        self.assertIn("ITERATIONS_PER_RUNNER must not exceed 100", result.stdout)

    def test_rejects_non_positive_iterations_per_runner(self):
        result = run_validation(1, "ubuntu-latest", 0)

        self.assertEqual(1, result.returncode)
        self.assertIn("ITERATIONS_PER_RUNNER must be a positive integer", result.stdout)


if __name__ == "__main__":
    unittest.main()
