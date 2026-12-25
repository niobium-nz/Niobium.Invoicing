import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("read_only_fixture", Path(__file__).with_name("read-only-fixture.py"))
wrapper = importlib.util.module_from_spec(spec)
spec.loader.exec_module(wrapper)

BILLER = "62198d0a-1847-44af-ae17-914f2ada08e2"
ENV = {"READONLY_API_URL": wrapper.ORIGIN, "READONLY_INVOICE_BILLER_ID": BILLER.upper(),
       "READONLY_INVOICE_ID": "123456789", "READONLY_EXPECTED_COMMIT": "a" * 40,
       "READONLY_INVOICE_TOKEN": "synthetic-fallback", "AZURE_STORAGE_KEY": "never-use"}
STORED = "synthetic-existing-token"
SUBSCRIPTION = "00000000-0000-4000-8000-000000000001"
TENANT = "00000000-0000-4000-8000-000000000002"
ENV.update(READONLY_AZURE_SUBSCRIPTION_ID=SUBSCRIPTION,READONLY_AZURE_TENANT_ID=TENANT)


def login():
    return subprocess.CompletedProcess([], 0, json.dumps({"id":SUBSCRIPTION,"tenant":TENANT}).encode(), b"")


def cli_results(entity):
    return [login(), entity]


def response(token=STORED, partition=BILLER, row="000123456789"):
    return subprocess.CompletedProcess([], 0, json.dumps({"partition": partition, "row": row, "token": token}).encode(), b"")


class FixtureCredentialTests(unittest.TestCase):
    def test_lookup_reads_one_exact_row_using_oidc_login_and_never_account_key(self):
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(response())) as cli:
            child, source, state = wrapper.resolve(ENV)
        self.assertEqual(("existing_table_credential", "verified"), (source, state))
        self.assertEqual(STORED, child["READONLY_INVOICE_TOKEN"])
        args = cli.call_args.args[0]
        self.assertEqual(["az", "storage", "entity", "show"], args[:4])
        self.assertEqual("login", args[args.index("--auth-mode") + 1])
        self.assertEqual(wrapper.ACCOUNT, args[args.index("--account-name") + 1])
        self.assertEqual("Invoice", args[args.index("--table-name") + 1])
        self.assertEqual(BILLER, args[args.index("--partition-key") + 1])
        self.assertEqual("000123456789", args[args.index("--row-key") + 1])
        self.assertNotIn("AZURE_STORAGE_KEY", cli.call_args.kwargs["env"])
        self.assertNotIn("READONLY_INVOICE_TOKEN", cli.call_args.kwargs["env"])

    def test_missing_secret_is_not_a_blocker_with_verified_saved_token(self):
        env = ENV | {"READONLY_INVOICE_TOKEN": ""}
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(response())):
            child, source, _ = wrapper.resolve(env)
        self.assertEqual(STORED, child["READONLY_INVOICE_TOKEN"])
        self.assertEqual("existing_table_credential", source)

    def test_permission_denial_uses_existing_configured_credential_when_available(self):
        denied = subprocess.CompletedProcess([], 1, b"", b"AuthorizationPermissionMismatch synthetic private diagnostic")
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(denied)*2):
            child, source, state = wrapper.resolve(ENV)
            self.assertEqual("synthetic-fallback", child["READONLY_INVOICE_TOKEN"])
            self.assertEqual(("existing_configured_credential", "permission denied"), (source, state))
            with self.assertRaisesRegex(wrapper.FixtureUnavailable, "^permission denied$"):
                wrapper.resolve(ENV | {"READONLY_INVOICE_TOKEN": ""})

    def test_a_missing_saved_token_can_use_an_already_configured_credential_only(self):
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(response(None))*2):
            self.assertEqual(("existing_configured_credential", "no saved fixture token"), wrapper.resolve(ENV)[1:])
            with self.assertRaisesRegex(wrapper.FixtureUnavailable, "no saved fixture token"):
                wrapper.resolve(ENV | {"READONLY_INVOICE_TOKEN": ""})

    def test_wrong_coordinates_or_missing_row_fail_before_any_http_request(self):
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(response(row="unexpected"))) as cli:
            with self.assertRaisesRegex(wrapper.FixtureUnavailable, "key mismatch"):
                wrapper.resolve(ENV)
            self.assertEqual(2, cli.call_count)
        missing = subprocess.CompletedProcess([], 1, b"", b"ResourceNotFound private data")
        with patch.object(wrapper.subprocess, "run", side_effect=cli_results(missing)):
            with self.assertRaisesRegex(wrapper.FixtureUnavailable, "designated fixture not found"):
                wrapper.resolve(ENV)
        with patch.object(wrapper.subprocess, "run") as cli:
            for env in (ENV | {"READONLY_API_URL": "https://test.api.invoicing.niobium.co.nz"},
                        ENV | {"READONLY_INVOICE_BILLER_ID": "bad"},
                        ENV | {"READONLY_INVOICE_ID": "0"},
                        ENV | {"READONLY_EXPECTED_COMMIT": "old"}):
                with self.assertRaises(wrapper.FixtureUnavailable):
                    wrapper.resolve(env)
            cli.assert_not_called()

    def test_wrong_Azure_login_refuses_even_configured_fallback(self):
        bad=subprocess.CompletedProcess([],0,json.dumps({"id":TENANT,"tenant":TENANT}).encode(),b"")
        with patch.object(wrapper.subprocess,"run",return_value=bad) as cli:
            with self.assertRaisesRegex(wrapper.FixtureUnavailable,"wrong production Azure login"):
                wrapper.resolve(ENV)
            self.assertEqual(1,cli.call_count)

    def test_wrapper_runs_the_real_unchanged_five_check_entry_and_reports_no_credential(self):
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "result.json"

            def run(command, **kwargs):
                if command[:3] == ["az","account","show"]:
                    return login()
                if command[0] == "az":
                    return response()
                self.assertTrue(command[1].endswith("read-only-deployment.py"))
                self.assertIn("--require-fixture", command)
                self.assertNotIn(STORED, command)
                self.assertEqual(STORED, kwargs["env"]["READONLY_INVOICE_TOKEN"])
                report.write_text(json.dumps({"success": True, "checks": [
                    {"check": "deployed_commit", "passed": True},
                    {"check": "missing_invoice", "passed": True},
                    {"check": "missing_link_token", "passed": True},
                    {"check": "existing_test_invoice_html", "passed": True},
                    {"check": "existing_test_invoice_wrong_token", "passed": True},
                ]}))
                return subprocess.CompletedProcess([], 0)
            with patch.object(wrapper.subprocess, "run", side_effect=run):
                self.assertEqual(0, wrapper.run(ENV, report))
            evidence = report.read_text()
            self.assertNotIn(STORED, evidence)
            self.assertNotIn(BILLER, evidence)
            self.assertEqual(5, len(json.loads(evidence)["checks"]))


if __name__ == "__main__":
    unittest.main()
