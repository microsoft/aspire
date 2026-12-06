import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("validate_test_filter.py")


def run_validation(test_filter):
    with tempfile.NamedTemporaryFile(mode="w+", encoding="utf-8") as output:
        env = os.environ.copy()
        env["TEST_FILTER"] = test_filter
        env["GITHUB_OUTPUT"] = output.name
        result = subprocess.run(
            [sys.executable, str(SCRIPT)],
            check=False,
            capture_output=True,
            text=True,
            env=env,
        )
        output.seek(0)
        output_value = output.read()
    return result, output_value


class TestFilterValidationTests(unittest.TestCase):
    def test_passes_supported_filter_arguments_as_json_array(self):
        result, output = run_validation('--filter-method "*.Example" --filter-not-trait "quarantined=true"')

        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(
            ["--filter-method", "*.Example", "--filter-not-trait", "quarantined=true"],
            json.loads(output.removeprefix("filter_args=")),
        )

    def test_rejects_unsupported_options(self):
        result, output = run_validation("--some-other-option value")

        self.assertEqual(1, result.returncode)
        self.assertIn("unsupported option or unsafe value", result.stdout)
        self.assertEqual("", output)

    def test_rejects_shell_metacharacters_in_values(self):
        result, output = run_validation('--filter-method "Example&Other"')

        self.assertEqual(1, result.returncode)
        self.assertIn("unsupported option or unsafe value", result.stdout)
        self.assertEqual("", output)

    def test_rejects_unpaired_arguments(self):
        result, output = run_validation("--filter-method")

        self.assertEqual(1, result.returncode)
        self.assertIn("option/value pairs", result.stdout)
        self.assertEqual("", output)


if __name__ == "__main__":
    unittest.main()
