"""Production readiness uses simulated Azure responses only."""
from contextlib import redirect_stdout
from io import StringIO
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4

import registration_readiness as audit

APP = str(uuid4())
OTHER = str(uuid4())
PRINCIPAL = str(uuid4())
IDENTITY = ("/subscriptions/example/resourceGroups/rg-niobium-identity-prod/providers/"
            "Microsoft.ManagedIdentity/userAssignedIdentities/niobiumidentity-id-prod")
NAMESPACE = "/subscriptions/example/resourceGroups/notify/providers/Microsoft.ServiceBus/namespaces/niobiumnotify-sb-prod"
QUEUE = NAMESPACE + "/queues/notifycommand"
SENDER = "/roleDefinitions/69a216fc-b8fb-44d8-bc22-1f3c2cd27a39"
ROW = dict(sender="sender@example.invalid", name="Example", subject="Verify your email", blob="mail/verify.html")
BODY = "{{VERIFICATIONCODE}} expires in {{VALIDITYMINUTES}} minutes."


class RegistrationReadinessTests(unittest.TestCase):
    def sender(self, grants, status="Active"):
        replies = [{IDENTITY: {"principalId": PRINCIPAL}}, [NAMESPACE], {"id": QUEUE, "status": status}, grants]
        with patch.object(audit, "azure", side_effect=replies) as run:
            audit.sender_access()
            self.assertEqual([args.args[:3] for args in run.call_args_list],
                             [("functionapp", "identity", "show"), ("servicebus", "namespace", "list"),
                              ("servicebus", "queue", "show"), ("role", "assignment", "list")])
            args = run.call_args.args
            self.assertEqual(QUEUE, args[args.index("--scope") + 1])
            self.assertEqual(PRINCIPAL, args[args.index("--assignee-object-id") + 1])
            self.assertIn("--include-inherited", args)

    def test_sender_requires_the_attached_production_identity_and_a_sendable_queue(self):
        self.sender([{"role": SENDER}])
        for grants in ([], [{"role": SENDER, "condition": "restricted"}], [{"role": "Reader"}]):
            with self.assertRaises(audit.Unverified):
                self.sender(grants)
        with self.assertRaises(audit.Unverified):
            self.sender([{"role": SENDER}], "SendDisabled")
        with patch.object(audit, "azure", return_value={IDENTITY.replace("prod", "test"): {"principalId": PRINCIPAL}}):
            with self.assertRaises(audit.Unverified):
                audit.sender_access()

    def template(self, row=ROW, body=BODY):
        def run(*args):
            self.assertEqual("login", args[args.index("--auth-mode") + 1])
            self.assertEqual("niobiumnotifystdprod", args[args.index("--account-name") + 1])
            if args[:3] == ("storage", "entity", "show"):
                self.assertEqual("Template", args[args.index("--table-name") + 1])
                self.assertEqual(APP, args[args.index("--partition-key") + 1])
                self.assertEqual("EmailVerification", args[args.index("--row-key") + 1])
                return row
            self.assertEqual(("storage", "blob", "download"), args[:3])
            self.assertEqual("templates", args[args.index("--container-name") + 1])
            self.assertEqual(APP + "/mail/verify.html", args[args.index("--name") + 1])
            Path(args[args.index("--file") + 1]).write_text(body, encoding="utf-8")
        with patch.object(audit, "azure", side_effect=run):
            audit.template(APP)

    def test_only_the_matching_template_with_both_placeholders_passes(self):
        self.template()
        for fields in (dict(subject="{{VERIFICATIONCODE}}"), dict(sender="invalid"), dict(name=""),
                       dict(blob="../other"), dict(blob="mail/%2fdata"), dict(blob="/absolute")):
            with self.assertRaises(audit.Unverified):
                self.template(ROW | fields)
        for body in ("{{VERIFICATIONCODE}}", "{{VALIDITYMINUTES}}", "{{verificationcode}}"):
            with self.assertRaises(audit.Unverified):
                self.template(body=body)

    def test_configuration_errors_do_not_hide_independent_checks_or_leak_input(self):
        output = StringIO()
        failed = subprocess.CompletedProcess([], 1, b"", b"AuthorizationPermissionMismatch private detail")
        with patch.object(audit.subprocess, "run", return_value=failed), patch.object(audit, "template") as inspect, \
                redirect_stdout(output):
            result = audit.main({"IDENTITY_APPLICATION_ID": APP.upper(), "IDENTITY_ADDITIONAL_APPLICATION_IDS": OTHER})
        self.assertEqual(1, result)
        self.assertIn("IDENTITY_ASSERTION_ISSUER", output.getvalue())
        self.assertIn("IDENTITY_ASSERTION_PUBLIC_KEY", output.getvalue())
        self.assertIn("permission denied", output.getvalue())
        self.assertNotIn("private detail", output.getvalue())
        self.assertNotIn(APP, output.getvalue())
        self.assertEqual([APP, OTHER], [call.args[0] for call in inspect.call_args_list])

    def test_template_errors_distinguish_row_from_blob_without_disclosing_azure_details(self):
        cases = [
            ("entity", "You do not have the required permissions needed to perform this operation.",
             "template row, read permission denied"),
            ("entity", "The specified resource does not exist.", "template row, resource not found"),
            ("entity", "unrecognized arguments: --select", "template row, unsupported CLI arguments"),
            ("blob", "The request may be blocked by network rules of storage account.",
             "template body, access denied, check storage network rules"),
            ("blob", "AuthorizationPermissionMismatch", "template body, read permission denied"),
            ("blob", "BlobNotFound", "template body, resource not found"),
            ("blob", "private Azure failure", "template body, Azure read failed"),
        ]
        for kind, message, expected in cases:
            with self.subTest(message=message), redirect_stdout(StringIO()) as output:
                failed = subprocess.CompletedProcess([], 1, b"private body", (message + " private detail").encode())
                results = [failed]
                if kind == "blob":
                    results.insert(0, subprocess.CompletedProcess([], 0, json.dumps(ROW).encode()))
                with patch.object(audit.subprocess, "run", side_effect=results):
                    self.assertFalse(audit.check("EmailVerification", lambda: audit.template(APP)))
                self.assertEqual(f"UNVERIFIED EmailVerification ({expected})", output.getvalue().strip())
        with patch.object(audit, "azure", return_value=None):
            with self.assertRaisesRegex(audit.Unverified, "template row not returned"):
                audit.template(APP)

    def test_optional_exchange_is_distinct_from_customer_oauth_and_registration(self):
        settings = dict(IDENTITY_APPLICATION_ID=APP, IDENTITY_ASSERTION_ISSUER="issuer",
                        IDENTITY_ASSERTION_PUBLIC_KEY="-----BEGIN PUBLIC KEY-----\nAQ==\n-----END PUBLIC KEY-----",
                        MCP_OAUTH_ACCESS="read-draft")
        with patch.object(audit, "template"), patch.object(audit, "sender_access"), \
                patch.object(audit.subprocess, "run", return_value=subprocess.CompletedProcess([], 0)), \
                redirect_stdout(StringIO()) as output:
            self.assertEqual(0, audit.main(settings))
            self.assertIn("exchange disabled", output.getvalue())
            self.assertEqual(1, audit.main(settings | dict(IDENTITY_EXCHANGE_CLIENT_ID="client")))
            self.assertEqual(1, audit.main(settings | dict(IDENTITY_APPLICATION_ID="../bad")))
            self.assertEqual(1, audit.main(settings | dict(IDENTITY_ADDITIONAL_APPLICATION_IDS=APP)))
            self.assertEqual(0, audit.main(settings | dict(IDENTITY_EXCHANGE_CLIENT_ID="client",
                                                          IDENTITY_EXCHANGE_RESOURCE="https://example.invalid/api")))
            self.assertIn("exchange inputs configured", output.getvalue())

    def test_job_uses_current_main_only_and_no_customer_or_fixture_secrets(self):
        workflow = Path(__file__).resolve().parents[1] / ".github/workflows/registration-readiness.yml"
        text = workflow.read_text()
        self.assertIn("github.ref == 'refs/heads/main'", text)
        self.assertIn("environment: prod", text)
        self.assertIn("ref: ${{ github.sha }}", text)
        self.assertLess(text.index("data.commit.sha !== context.sha"), text.index("uses: azure/login@"))
        for forbidden in ("MCP_OAUTH_", "TEST_", "secrets.IDENTITY_", "pull_request", "azd ", "upload-artifact"):
            self.assertNotIn(forbidden, text)
