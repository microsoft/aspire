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
                        "Link": '<https://api.github.com/repos/microsoft/aspire/actions/runs?page=2>; rel="next"'})
                return _Response(b'{"workflow_runs":[2]}')

        client = GitHubClient("microsoft/aspire", ["first-token", "second-token"], opener=Opener())
        result = client.run(["gh", "api", "--paginate", "--slurp",
                             "/repos/microsoft/aspire/actions/runs"], timeout=10)

        self.assertEqual(json.loads(result.stdout), [{"workflow_runs": [1]}, {"workflow_runs": [2]}])
        self.assertEqual([auth for _, auth, _ in calls],
                         ["Bearer first-token", "Bearer second-token", "Bearer first-token", "Bearer second-token"])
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
            result = run._collector_runner("microsoft/aspire")(["az", "devops", "invoke"], text=True, timeout=1)
            self.assertEqual(result.stderr,
                             "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.")

    def test_missing_credentials_fail_before_collection(self):
        with patch.dict(os.environ, {}, clear=True):
            with self.assertRaisesRegex(ValueError, "active GitHub account"):
                run._collector_runner("microsoft/aspire")


if __name__ == "__main__":
    unittest.main()
