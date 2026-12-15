"""Exercise the reviewed access policy with synthetic inputs and no Azure access."""
import base64
import json
from pathlib import Path
import re
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4

import deployment_identity as policy

ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = ROOT / ".github/reviewed-pipelines/azure-deploy.yml"
OAUTH = "APPSETTING_INVOICEMCPOAUTHOPTIONS__"
APPS = "APPSETTING_INVOICEIDENTITYOPTIONS__APPLICATIONS__"
CLIENT = OAUTH + "CLIENTS__0__"


class ApplicationSettingsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        private = subprocess.check_output(["openssl", "genrsa", "2048"])
        public = subprocess.check_output(["openssl", "pkey", "-pubout"], input=private).decode()
        cls.inputs = {
            "IDENTITY_APPLICATION_ID": str(uuid4()), "IDENTITY_ADDITIONAL_APPLICATION_IDS": str(uuid4()),
            "IDENTITY_ASSERTION_ISSUER": "synthetic-issuer", "IDENTITY_ASSERTION_PUBLIC_KEY": public,
            "IDENTITY_EXCHANGE_CLIENT_ID": "synthetic", "IDENTITY_EXCHANGE_RESOURCE": "https://example.invalid/api",
            "MCP_OAUTH_CLIENT_ID": "example", "MCP_OAUTH_ACCESS": "read",
            "MCP_OAUTH_CALLBACK": "https://chatgpt.com/synthetic/callback",
        }
        cls.inputs["EMAIL_REGISTRATION_APP_IDS"] = ",".join(
            cls.inputs[key] for key in ("IDENTITY_APPLICATION_ID", "IDENTITY_ADDITIONAL_APPLICATION_IDS"))
        cls.credentials = {
            "MCP_OAUTH_CLIENT_SECRET": "synthetic-client-secret-0123456789",
            "MCP_OAUTH_SIGNING_KEY": base64.b64encode(b"k" * 32).decode(),
        }

    def env(self, stage):
        return dict(self.inputs, AZURE_ENV_NAME=stage, CUSTOM_DOMAIN_NAME=policy.HOSTS[stage],
                    AZURE_RESOURCE_GROUP="synthetic")

    def reference(self, stage):
        return f"https://niobiuminvoicing-kv-{stage}.vault.azure.net/secrets/{policy.KEY_NAME}/" + "a" * 32

    def test_persistent_policy_between_revisions_and_independent_exchange(self):
        for stage in ("test", "prod"):
            for mode in ("read", "read-draft", "disabled", ""):
                env = self.env(stage) | {"MCP_OAUTH_ACCESS": mode}
                hashed = policy.digest(self.credentials)
                ref = self.reference(stage)
                registrations = []
                for commit in ("a" * 40, "b" * 40):
                    inputs = env | {"GITHUB_SHA": commit, "TEST_INVOICE_BILLER": str(uuid4())}
                    settings = policy.user_settings(inputs) | policy.oauth_settings(inputs, hashed, ref)
                    self.assertEqual(self.inputs["IDENTITY_APPLICATION_ID"], settings[APPS + "0"])
                    self.assertEqual(self.inputs["IDENTITY_ADDITIONAL_APPLICATION_IDS"], settings[APPS + "1"])
                    self.assertFalse(any("BINDING" in key or "SUBJECT" in key or "TEST_" in key for key in settings))
                    self.assertNotIn(inputs["TEST_INVOICE_BILLER"], settings.values())
                    self.assertEqual("token", settings["APPSETTING_IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT"])
                    if mode in policy.SCOPES:
                        self.assertEqual(policy.SCOPES[mode], settings[CLIENT + "ALLOWEDSCOPES"])
                        self.assertEqual(hashed, settings[CLIENT + "CLIENTSECRETSHA256"])
                        self.assertEqual("https://" + policy.HOSTS[stage] + "/mcp", settings[OAUTH + "RESOURCE"])
                        self.assertIn(ref, settings[OAUTH + "SIGNINGKEY"])
                    else:
                        self.assertFalse(any(key.startswith(OAUTH) for key in settings))
                    registrations.append(settings)
                self.assertEqual(*registrations)

    def test_invalid_configuration_fails_closed(self):
        for stage in ("test", "prod"):
            env = self.env(stage)
            for name, bad in (
                ("IDENTITY_APPLICATION_ID", "not-an-app"),
                ("IDENTITY_APPLICATION_ID", "00000000-0000-0000-0000-000000000000"),
                ("IDENTITY_ADDITIONAL_APPLICATION_IDS", env["IDENTITY_APPLICATION_ID"].upper()),
                ("IDENTITY_ADDITIONAL_APPLICATION_IDS", "bad,"),
                ("IDENTITY_ASSERTION_ISSUER", " "),
                ("IDENTITY_ASSERTION_PUBLIC_KEY", "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----"),
                ("IDENTITY_EXCHANGE_RESOURCE", "https://example.invalid/mcp"),
                ("IDENTITY_EXCHANGE_RESOURCE", ""),
                ("IDENTITY_EXCHANGE_CLIENT_ID", ""),
                ("MCP_OAUTH_ACCESS", "draft"),
                ("MCP_OAUTH_CLIENT_ID", "*"),
                ("MCP_OAUTH_CALLBACK", "https://chatgpt.com.example.invalid/callback"),
                ("MCP_OAUTH_CALLBACK", "https://chatgpt.com/*"),
                ("CUSTOM_DOMAIN_NAME", "example.invalid"),
            ):
                with self.subTest(name=name, stage=stage):
                    with self.assertRaisesRegex(SystemExit, name):
                        policy.user_settings(env | {name: bad})
            with self.assertRaises(SystemExit):
                policy.oauth_settings(env, "b" * 64, self.reference("prod" if stage == "test" else "test"))
        for name, value in (("MCP_OAUTH_CLIENT_SECRET", ""), ("MCP_OAUTH_SIGNING_KEY", "invalid"),
                            ("MCP_OAUTH_SIGNING_KEY", base64.b64encode(b"k" * 31).decode()),
                            ("MCP_OAUTH_CLIENT_SECRET", (b"k" * 32).hex()),
                            ("MCP_OAUTH_CLIENT_SECRET", self.credentials["MCP_OAUTH_SIGNING_KEY"])):
            with self.assertRaises(SystemExit):
                policy.digest(self.credentials | {name: value})

    def test_email_signup_per_application_and_test_only_synthetic_access(self):
        field = "EMAIL_REGISTRATION_APP_IDS"
        prefix = "APPSETTING_INVOICEIDENTITYOPTIONS__SELFREGISTRATIONAPPS__"
        for stage in ("test", "prod"):
            env = self.env(stage) | {"TEST_IDENTITY_LOGIN_READ_SAS": "never a runtime setting"}
            projected = policy.user_settings(env)
            self.assertEqual(env["IDENTITY_ADDITIONAL_APPLICATION_IDS"], projected[prefix + "1"])
            self.assertNotIn("never a runtime setting", projected.values())
            for value in (str(uuid4()), env[field] + "," + env["IDENTITY_APPLICATION_ID"], env[field] + ","):
                with self.assertRaisesRegex(SystemExit, field):
                    policy.user_settings(env | {field: value})
        with self.assertRaisesRegex(SystemExit, field):
            policy.user_settings(self.env("test") | {field: self.inputs["IDENTITY_APPLICATION_ID"]})
        self.assertNotIn(prefix + "0", policy.user_settings(self.env("prod") | {field: ""}))

    def test_production_can_enable_either_surface_separately_or_neither(self):
        env = self.env("prod")
        for name in ("IDENTITY_EXCHANGE_CLIENT_ID", "IDENTITY_EXCHANGE_RESOURCE"):
            del env[name]
        actual = policy.user_settings(env)
        self.assertIn(APPS + "0", actual)
        self.assertFalse(any("EXCHANGE" in key for key in actual))
        minimal = {"AZURE_ENV_NAME": "prod", "CUSTOM_DOMAIN_NAME": policy.HOSTS["prod"]}
        self.assertEqual({"APPSETTING_BILLINGOPTIONS__GETINVOICEENDPOINT": "https://" + policy.HOSTS["prod"]},
                         policy.user_settings(minimal))
        with self.assertRaises(SystemExit):
            policy.user_settings(minimal | {"MCP_OAUTH_ACCESS": "read"})

    def test_only_a_digest_and_versioned_reference_reach_azd(self):
        for stage in ("test", "prod"):
            env = self.env(stage)
            reference = self.reference(stage)
            if stage == "test":
                env.update(REVIEWED_OAUTH_ACCESS="read", REVIEWED_CLIENT_DIGEST=policy.digest(self.credentials),
                           REVIEWED_KEY_REFERENCE=reference)
                with self.assertRaises(SystemExit):
                    policy.publish(env | {"REVIEWED_OAUTH_ACCESS": "disabled"})
            else:
                env.update(self.credentials)
            commands = []

            def run(args, **kwargs):
                if args[0] == "openssl":
                    return subprocess.CompletedProcess(args, 0)
                commands.append(args[1])
                projected = kwargs["env"]
                for value in self.credentials.values():
                    self.assertNotIn(value, projected.values())
                self.assertEqual(policy.digest(self.credentials), projected[CLIENT + "CLIENTSECRETSHA256"])
                self.assertIn(reference, projected[OAUTH + "SIGNINGKEY"])

            with patch.object(policy, "signing_reference", return_value=reference) as vault, \
                    patch.object(subprocess, "run", side_effect=run):
                policy.publish(env)
            self.assertEqual(1 if stage == "prod" else 0, vault.call_count)
            self.assertEqual(["package", "provision", "deploy"], commands)

    def test_disabled_production_still_has_the_required_platform_verifier(self):
        production = WORKFLOW.read_text().split("\n  prod:")[1]
        key = "APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY"
        match = re.search(r"^          " + key + r": '([^']+)'$", production, re.MULTILINE)
        self.assertIsNotNone(match)
        minimal = {"AZURE_ENV_NAME": "prod", "CUSTOM_DOMAIN_NAME": policy.HOSTS["prod"], key: match[1]}
        with patch.object(subprocess, "run") as run:
            policy.publish(minimal)
            for call in run.call_args_list:
                env = call.kwargs["env"]
                self.assertEqual(match[1], env[key])
                self.assertNotIn(APPS + "0", env)
                self.assertNotIn(OAUTH + "ENABLED", env)
        self.assertEqual(self.inputs["IDENTITY_ASSERTION_PUBLIC_KEY"].strip(), policy.user_settings(self.env("prod"))[key])

    def test_versioned_vault_creation_rotation_and_readback(self):
        env = self.env("test") | self.credentials
        for mode in ("absent", "matching", "rotate", "disabled", "forbidden", "mismatch"):
            writes = []

            def azure(args, **kwargs):
                self.assertNotIn(env["MCP_OAUTH_SIGNING_KEY"], args)
                command = args[2:4]
                if command == ["secret", "list"]:
                    result = [] if mode == "absent" else [policy.KEY_NAME.lower()]
                elif command == ["secret", "set"]:
                    self.assertEqual(env["MCP_OAUTH_SIGNING_KEY"], Path(args[args.index("--file") + 1]).read_text())
                    writes.append(True)
                    result = self.reference("test")
                elif command == ["secret", "show"]:
                    previous = mode == "mismatch" or (mode == "rotate" and not writes)
                    result = {"id": self.reference("test"), "attributes": {"enabled": mode != "disabled"},
                              "value": base64.b64encode(b"a" * 32).decode() if previous else env["MCP_OAUTH_SIGNING_KEY"]}
                else:
                    result = "vault"
                return subprocess.CompletedProcess(args, int(mode == "forbidden"), stdout=json.dumps(result))

            with patch.object(subprocess, "run", side_effect=azure):
                if mode in ("forbidden", "disabled", "mismatch"):
                    with self.assertRaises(SystemExit):
                        policy.signing_reference(env)
                else:
                    self.assertEqual(self.reference("test"), policy.signing_reference(env))
            self.assertEqual(int(mode in ("absent", "rotate", "mismatch")), len(writes))

    def test_credential_boundaries_and_fixture_names(self):
        workflow = WORKFLOW.read_text()
        for forbidden in ("IDENTITY_MAPPED_SUBJECT_ID", "MCP_MANAGEMENT_GROUP_ID", "MCP_BILLER_ID",
                          "INVOICEIDENTITYBINDINGOPTIONS", "REFERENCE_", "PILOT_COMMIT"):
            self.assertNotIn(forbidden, workflow)
        verify, prepare = workflow.split("\n  prepare:")
        prepare, deploy = prepare.split("\n  deploy-test:")
        deploy, candidate = deploy.split("\n  test:")
        candidate, trusted = candidate.split("\n  trusted-test:")
        trusted, production = trusted.split("\n  prod:")
        self.assertIn("ref: refs/heads/main", verify)
        self.assertIn("authorizePublisher", verify)
        self.assertIn("needs: [publisher, runner]", prepare)
        self.assertIn("requireDeploymentReview", prepare)
        self.assertIn("requireDeploymentReview", trusted)
        self.assertLess(prepare.index("requireDeploymentReview"), prepare.index("azure/login@"))
        self.assertIn("environment: test-runner", candidate)
        self.assertIn("environment: test\n", deploy)
        self.assertIn("environment: test\n", trusted)
        self.assertIn("Confirm the verification identity", candidate)
        self.assertIn("Separate verification and publisher principals", prepare)
        self.assertNotIn("INVOICING-EXCHANGE-TEST-SIGN-INS", workflow)
        self.assertNotIn("keyvault", candidate)
        self.assertNotIn("python scripts/test-resources.py configure", candidate)
        self.assertNotIn("azd ", candidate)
        self.assertEqual(2, workflow.count("TEST_IDENTITY_LOGIN_READ_SAS:"))
        for runner in (trusted, candidate):
            self.assertIn("TEST_IDENTITY_LOGIN_READ_SAS: ${{ secrets.TEST_IDENTITY_LOGIN_READ_SAS }}", runner)
        for job in (prepare, deploy, production):
            self.assertNotIn("TEST_IDENTITY_LOGIN_READ_SAS", job)
            self.assertIn("EMAIL_REGISTRATION_APP_IDS: ${{ vars.EMAIL_REGISTRATION_APP_IDS }}", job)
        self.assertIn("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS:", candidate)
        self.assertIn("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS:", trusted)
        self.assertNotIn("steps.source.outputs.available", trusted)
        self.assertIn("ref: ${{ needs.publisher.outputs.main }}", prepare)
        self.assertIn("needs: [publisher, prepare]", deploy)
        self.assertIn("needs: [publisher, runner, prepare, deploy-test]", candidate)
        self.assertIn("TEST_OAUTH_VERIFICATION: discovery", candidate)
        self.assertIn("TEST_OAUTH_VERIFICATION: interactive", trusted)
        self.assertIn("ref: ${{ steps.source.outputs.sha }}", trusted)
        self.assertIn("github.event.pull_request.merged == true", production)
        self.assertIn("--require-fixture", production)
        for secret in self.credentials:
            self.assertNotIn("secrets." + secret, deploy + candidate + verify)
            self.assertIn("secrets." + secret, prepare)
            self.assertIn("secrets." + secret, production)
        self.assertNotIn("secrets.MCP_OAUTH_SIGNING_KEY", trusted)
        self.assertIn("secrets.MCP_OAUTH_CLIENT_SECRET", trusted)
        self.assertNotIn("secrets.TEST_INVOICE_TOKEN", prepare + candidate + trusted)
        self.assertIn("secrets.TEST_INVOICE_TOKEN", production)
        for job in (trusted, prepare, production):
            self.assertIn("vars.TEST_INVOICE_BILLER", job)
            self.assertIn("vars.TEST_INVOICE_ID", job)
        self.assertIn("TEST_INVOICE_BILLER: ${{ needs.prepare.outputs.biller }}", candidate)
        self.assertIn("TEST_INVOICE_ID: ${{ needs.prepare.outputs.invoice }}", candidate)
        for job in (deploy, production):
            publish = job.split("- name: Publish\n")[1].split("run: python3 scripts/deployment_identity.py publish")[0]
            self.assertNotRegex(publish, r"(?:vars|secrets)\.TEST_")
            self.assertEqual(set(self.inputs), set(re.findall(r"vars\.((?:IDENTITY_|MCP_|EMAIL_)\w+)", publish)))
