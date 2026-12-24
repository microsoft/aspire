import datetime as dt
import io
import json
import os
import subprocess
import tempfile
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from unittest.mock import patch

import ci_health as health
from github_api import GitHubClient, _SafeRedirect
import run


class _Response(io.BytesIO):
    def __init__(self, value, headers=None):
        super().__init__(value)
        self.headers = headers or {}


class CredentialTests(unittest.TestCase):
    def test_github_uses_active_tokens_directly_and_falls_back_per_account(self):
        calls = []

        class Opener:
            def open(self, request, timeout):
                calls.append((request.full_url, request.get_header("Authorization"), timeout))
                if request.get_header("Authorization") == "Bearer first-token":
                    raise urllib.error.HTTPError(request.full_url, 403, "forbidden", {}, None)
                if len(calls) == 2:
                    return _Response(b'{"workflow_runs":[1]}', {
                        "Link": '<https://api.github.com/repositories/696529789/actions/runs?page=2>; rel="next"'})
                return _Response(b'{"workflow_runs":[2]}')

        client = GitHubClient("microsoft/aspire", ["first-token", "second-token"], opener=Opener())
        result = client.run(["gh", "api", "--paginate", "--slurp",
                             "/repos/microsoft/aspire/actions/runs"], timeout=10)

        self.assertEqual(json.loads(result.stdout), [{"workflow_runs": [1]}, {"workflow_runs": [2]}])
        self.assertEqual([auth for _, auth, _ in calls],
                         ["Bearer first-token", "Bearer second-token", "Bearer first-token", "Bearer second-token"])
        self.assertEqual(calls[-1][0], "https://api.github.com/repos/microsoft/aspire/actions/runs?page=2")
        self.assertTrue(all("token" not in url for url, _, _ in calls))

    def test_github_rejects_cross_repository_and_unsafe_pagination(self):
        client = GitHubClient("microsoft/aspire", ["selected-token"], opener=object())
        with self.assertRaisesRegex(ValueError, "outside the configured repository"):
            client.run(["gh", "api", "/repos/other/project/actions/runs"], timeout=1)

        class Opener:
            def open(self, request, timeout):
                return _Response(b"{}", {"Link": '<https://api.github.com/repos/other/project/actions/runs?page=2>; rel="next"'})

        client = GitHubClient("microsoft/aspire", ["selected-token"], opener=Opener())
        with self.assertRaisesRegex(ValueError, "unsafe URL"):
            client.run(["gh", "api", "--paginate", "--slurp",
                        "/repos/microsoft/aspire/actions/runs"], timeout=1)

    def test_redirect_never_forwards_authorization(self):
        request = urllib.request.Request("https://api.github.com/repos/microsoft/aspire/actions/artifacts/1/zip",
                                         headers={"Authorization": "Bearer selected-token"})
        handler = _SafeRedirect()
        redirected = handler.redirect_request(request, None, 302, "found", {},
                                             "https://example.blob.core.windows.net/artifact")
        self.assertIsNone(redirected.get_header("Authorization"))
        with self.assertRaisesRegex(ValueError, "unsafe URL"):
            handler.redirect_request(request, None, 302, "found", {}, "http://example.test/artifact")

    def test_github_timeout_uses_collector_retry_contract(self):
        class Opener:
            def open(self, request, timeout):
                raise TimeoutError("timed out")

        client = GitHubClient("microsoft/aspire", ["selected-token"], opener=Opener())
        with self.assertRaises(subprocess.TimeoutExpired):
            client.run(["gh", "api", "/repos/microsoft/aspire/actions/runs"], timeout=1)

    def test_azure_inherits_its_own_credentials_but_not_github_credentials(self):
        env = {
            "ASPIRE_TEAM_CI_GITHUB_TOKENS": json.dumps(["selected-token"]),
            "AZURE_DEVOPS_EXT_PAT": "azure-private-token",
            "GH_TOKEN": "unselected-token",
            "COPILOT_GH_ACCOUNT_github_2E_com_other": "another-token",
            "COPILOT_AGENT_SESSION_ID": "correlation",
            "ASPIRE_TEAM_CI_AZURE_COMMAND": json.dumps(["/azure/python", "-IBm", "azure.cli"]),
        }
        with patch.dict(os.environ, env, clear=True), patch("run.subprocess.run") as execute:
            execute.return_value = subprocess.CompletedProcess(["az"], 1, "",
                "selected-token azure-private-token")
            runner = run._collector_runner("microsoft/aspire")
            result = runner(["az", "devops", "invoke"], text=True, timeout=1)
            self.assertEqual(execute.call_args.args[0], ["/azure/python", "-IBm", "azure.cli", "devops", "invoke"])
            azure_env = execute.call_args.kwargs["env"]
            self.assertEqual(azure_env["AZURE_DEVOPS_EXT_PAT"], "azure-private-token")
            self.assertEqual(azure_env["AZURE_EXTENSION_USE_DYNAMIC_INSTALL"], "no")
            self.assertEqual(set(azure_env), {"AZURE_DEVOPS_EXT_PAT", "AZURE_EXTENSION_USE_DYNAMIC_INSTALL"})
            self.assertEqual(result.stderr, "[REDACTED] [REDACTED]")
            self.assertEqual(health._collector_redact("selected-token azure-private-token"),
                             "[REDACTED] [REDACTED]")

    def test_provider_output_is_redacted_before_it_reaches_the_checkpoint(self):
        env = {"ASPIRE_TEAM_CI_GITHUB_TOKENS": json.dumps(["selected-token"]),
               "AZURE_DEVOPS_EXT_PAT": "azure-private-token"}
        class Opener:
            def open(self, request, timeout):
                return _Response(b'{"workflow_runs":[{"name":"selected-token azure-private-token"}]}')

        with patch.dict(os.environ, env, clear=True), patch("github_api.urllib.request.build_opener", return_value=Opener()):
            runner = run._collector_runner("microsoft/aspire")
            value = health._run_collector_json(["gh", "api", "/repos/microsoft/aspire/actions/runs"],
                                               runner, expected_type=dict)
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "checkpoint.json"
                health._save_rolling_provider_file(path, value, runner)
                self.assertEqual(json.loads(path.read_text()), {
                    "workflow_runs": [{"name": "[REDACTED] [REDACTED]"}]})

    def test_azure_authentication_errors_use_canvas_guidance(self):
        with patch.dict(os.environ, {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["selected-token"]'}, clear=True), \
                patch("run.subprocess.run") as execute:
            execute.return_value = subprocess.CompletedProcess(["az"], 1, "", "TF400813: authentication failed")
            with self.assertRaises(run.ProviderAuthenticationError) as error:
                run._collector_runner("microsoft/aspire")(["az", "devops", "invoke"], text=True, timeout=1)
            self.assertEqual(error.exception.code, "azdo_auth_required")
            self.assertEqual(str(error.exception),
                             "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.")

    def test_provider_access_checks_both_credentials_even_with_cached_data(self):
        config = {"lanes": [
            {"provider": "azure-devops", "organization": "dnceng", "project": "internal", "definition_id": 1602},
            {"provider": "azure-devops", "organization": "dnceng", "project": "internal", "definition_id": 1602},
        ]}
        now = dt.datetime(2026, 12, 24, tzinfo=dt.timezone.utc)
        env = {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["selected-token"]'}

        class Opener:
            def open(self, request, timeout):
                return _Response(b'{"workflow_runs":[]}')

        with patch.dict(os.environ, env, clear=True), \
                patch("github_api.urllib.request.build_opener", return_value=Opener()), \
                patch("run.subprocess.run") as execute:
            execute.return_value = subprocess.CompletedProcess(["az"], 1, "", "Please run az login")
            runner = run._collector_runner("microsoft/aspire")
            with self.assertRaises(run.ProviderAuthenticationError) as error:
                run._check_provider_access(config, runner, now)
            self.assertEqual(error.exception.code, "azdo_auth_required")
            self.assertEqual(execute.call_count, 1)

            execute.return_value = subprocess.CompletedProcess(["az"], 0, '{"count":0,"value":[]}', "")
            run._check_provider_access(config, runner, now)
            self.assertEqual(execute.call_count, 2)
            self.assertIn("$top=1", execute.call_args.args[0])

    def test_provider_access_rejects_invalid_github_token_before_azure_collection(self):
        class Opener:
            def open(self, request, timeout):
                raise urllib.error.HTTPError(request.full_url, 401, "bad credentials", {}, None)

        with patch.dict(os.environ, {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["expired"]'}, clear=True), \
                patch("github_api.urllib.request.build_opener", return_value=Opener()), \
                patch("run.subprocess.run") as execute:
            runner = run._collector_runner("microsoft/aspire")
            with self.assertRaises(run.ProviderAuthenticationError) as error:
                run._check_provider_access({"lanes": []}, runner, dt.datetime.now(dt.timezone.utc))
            self.assertEqual(error.exception.code, "github_auth_required")
            self.assertIn("GitHub token is required or invalid", str(error.exception))
            execute.assert_not_called()

    def test_provider_access_explains_when_a_token_cannot_read_the_repository(self):
        class Opener:
            def open(self, request, timeout):
                raise urllib.error.HTTPError(request.full_url, 404, "not found", {}, None)

        with patch.dict(os.environ, {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["selected-token"]'}, clear=True), \
                patch("github_api.urllib.request.build_opener", return_value=Opener()):
            runner = run._collector_runner("microsoft/aspire")
            with self.assertRaises(run.ProviderAuthenticationError) as error:
                run._check_provider_access({"lanes": []}, runner, dt.datetime.now(dt.timezone.utc))
            self.assertEqual(error.exception.code, "github_access_denied")
            self.assertIn("Check repository and Actions permissions in Accounts", str(error.exception))

    def test_provider_access_retries_secondary_rate_limit_with_quota_remaining(self):
        class Opener:
            attempts = 0

            def open(self, request, timeout):
                self.attempts += 1
                if self.attempts == 1:
                    raise urllib.error.HTTPError(request.full_url, 403, "forbidden",
                        {"Retry-After": "1", "X-RateLimit-Remaining": "100"}, None)
                return _Response(b'{"workflow_runs":[]}')

        opener = Opener()
        with patch.dict(os.environ, {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["selected-token"]'}, clear=True), \
                patch("github_api.urllib.request.build_opener", return_value=opener):
            runner = run._collector_runner("microsoft/aspire")
            run._check_provider_access({"lanes": []}, runner, dt.datetime.now(dt.timezone.utc))
        self.assertEqual(opener.attempts, 2)

    def test_auth_failure_is_structured_without_a_traceback(self):
        stdout, stderr = io.StringIO(), io.StringIO()
        failure = run.ProviderAuthenticationError("azdo_auth_required",
            "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.")
        with patch("run.run", side_effect=failure), patch("sys.stdout", stdout), patch("sys.stderr", stderr):
            self.assertEqual(run.main(["--out", "unused"]), 1)
        self.assertEqual(json.loads(stdout.getvalue()), {
            "ok": False, "code": "azdo_auth_required", "error": str(failure)})
        self.assertEqual(stderr.getvalue(), str(failure) + "\n")

    def test_missing_azure_auth_does_not_write_a_successful_report(self):
        class Opener:
            def open(self, request, timeout):
                return _Response(b'{"workflow_runs":[]}')

        stdout, stderr = io.StringIO(), io.StringIO()
        config = Path(__file__).resolve().parents[1] / "config.json"
        with tempfile.TemporaryDirectory() as directory, \
                patch.dict(os.environ, {"ASPIRE_TEAM_CI_GITHUB_TOKENS": '["selected-token"]'}, clear=True), \
                patch("github_api.urllib.request.build_opener", return_value=Opener()), \
                patch("run.subprocess.run") as execute, \
                patch("run._seed") as seed, patch("sys.stdout", stdout), patch("sys.stderr", stderr):
            execute.return_value = subprocess.CompletedProcess(["az"], 1, "", "Please run az login")
            output = Path(directory) / "report"
            self.assertEqual(run.main(["--out", str(output), "--config", str(config)]), 1)
            self.assertEqual(json.loads(stdout.getvalue()), {
                "ok": False, "code": "azdo_auth_required",
                "error": "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT."})
            self.assertFalse((output / "run-summary.json").exists())
            self.assertNotIn("Traceback", stderr.getvalue())
            seed.assert_not_called()

    def test_missing_credentials_fail_before_collection(self):
        with patch.dict(os.environ, {}, clear=True):
            with self.assertRaisesRegex(ValueError, "active GitHub account"):
                run._collector_runner("microsoft/aspire")


if __name__ == "__main__":
    unittest.main()
