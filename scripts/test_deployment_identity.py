"""Exercise the reviewed access policy with synthetic inputs and no Azure access."""
import base64
from contextlib import ExitStack, nullcontext
import hashlib
import tempfile
import textwrap
import json
from pathlib import Path
import re
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4
from zipfile import ZipFile

import importlib.util
import release_custody
from test_release_custody import immutable_metadata
ROOT = Path(__file__).resolve().parents[1]
STAGED = ROOT / ".github/reviewed-pipelines"
def reviewed_pair(staged,root):
    # A helper-only preparation may create the staging directory without
    # staging the coupled workflow/Python publisher. Test the actual active
    # predecessor unless the exact pair exists. A partial pair is an error.
    helper=staged/"deployment_identity.py"
    workflow=staged/"azure-deploy.yml"
    if helper.is_file()!=workflow.is_file():
        raise RuntimeError("Incomplete reviewed staged publisher pair.")
    return (helper,workflow) if helper.is_file() else (root/"scripts/deployment_identity.py",root/".github/workflows/azure-deploy.yml")


HELPER,WORKFLOW = reviewed_pair(STAGED,ROOT)
spec = importlib.util.spec_from_file_location("staged_billee_publisher", HELPER)
policy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(policy)

OAUTH = "APPSETTING_INVOICEMCPOAUTHOPTIONS__"
APPS = "APPSETTING_INVOICEIDENTITYOPTIONS__APPLICATIONS__"
CLIENT = OAUTH + "CLIENTS__0__"


class ReviewedPairSelectionTests(unittest.TestCase):
    def test_helper_only_preparation_keeps_exact_active_pair(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            staged=root/".github/reviewed-pipelines"
            (staged/"protected/scripts").mkdir(parents=True)
            (staged/"protected/scripts/release_custody.py").write_text("# fictional staged helper")
            self.assertEqual((root/"scripts/deployment_identity.py",root/".github/workflows/azure-deploy.yml"),
                             reviewed_pair(staged,root))
            (staged/"deployment_identity.py").write_text("# fictional incomplete pair")
            with self.assertRaisesRegex(RuntimeError,"Incomplete"):
                reviewed_pair(staged,root)
            (staged/"azure-deploy.yml").write_text("# fictional pair")
            self.assertEqual((staged/"deployment_identity.py",staged/"azure-deploy.yml"),reviewed_pair(staged,root))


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
            "MCP_OAUTH_WORKFLOW_PERMISSIONS": "",
        }
        if hasattr(policy, "signed_client_enabled"):
            cls.inputs["MCP_OAUTH_TEST_SIGNED_CHATGPT"] = ""
        cls.credentials = {
            "MCP_OAUTH_CLIENT_SECRET": "synthetic-client-secret-0123456789",
            "MCP_OAUTH_SIGNING_KEY": base64.b64encode(b"k" * 32).decode(),
        }

    def setUp(self):
        # Each synthetic policy case supplies its wire version independently of the
        # current checkout's activated manifest. Explicit temporary manifest paths
        # still exercise the actual parser; version-2 cases override this fixture.
        actual_manifest_version = policy.manifest_version
        fixture = patch.object(policy, "manifest_version",
                               side_effect=lambda path=None: actual_manifest_version(path) if path is not None else 1)
        fixture.start()
        self.addCleanup(fixture.stop)

    def env(self, stage, layout="true"):
        return dict(self.inputs, AZURE_ENV_NAME=stage, CUSTOM_DOMAIN_NAME=policy.HOSTS[stage],
                    AZURE_RESOURCE_GROUP="rg-niobium-invoicing-" + stage, REVIEWED_MCP_WIRE_VERSION="1",
                    REVIEWED_ITEM_LAYOUT_VALUE=layout,
                    REVIEWED_PREDECESSOR_IDENTITY=":".join(("historical-unmarked","a"*40,"b"*40,"123","1")))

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

    def test_workflow_permissions_are_explicit_independent_and_canonical(self):
        for stage in ("test", "prod"):
            for base in ("read", "read-draft"):
                env = self.env(stage) | {"MCP_OAUTH_ACCESS": base}
                hashed = policy.digest(self.credentials)
                ref = self.reference(stage)
                for configured, expected in (
                    ("", ""), ("directory", " invoicing.mcp.directory"),
                    ("customers", " invoicing.mcp.customers"), ("issue", " invoicing.mcp.issue"),
                    ("issue,directory", " invoicing.mcp.directory invoicing.mcp.issue"),
                    ("issue,customers,directory", " invoicing.mcp.directory invoicing.mcp.customers invoicing.mcp.issue"),
                ):
                    with self.subTest(stage=stage, base=base, configured=configured):
                        scopes = policy.oauth_settings(env | {policy.WORKFLOW_SETTING: configured}, hashed, ref)
                        self.assertEqual(policy.SCOPES[base] + expected, scopes[CLIENT + "ALLOWEDSCOPES"])

    def test_invalid_or_unreviewed_workflow_permissions_do_not_reach_azure(self):
        for stage in ("test", "prod"):
            env = self.env(stage)
            for invalid in ("directory,customers,", "customers,billees", "directory,billees,customers,issue", "directory, directory", "issue,issue", "unknown", "all", "issue\n"):
                for action in (policy.publish, policy.prepare):
                    with patch.object(subprocess, "run") as command:
                        with self.assertRaisesRegex(SystemExit, policy.WORKFLOW_SETTING):
                            action(env | {policy.WORKFLOW_SETTING: invalid})
                        command.assert_not_called()
            with patch.object(subprocess, "run") as command:
                with self.assertRaisesRegex(SystemExit, policy.WORKFLOW_SETTING):
                    policy.publish(env | {"MCP_OAUTH_ACCESS": "disabled", policy.WORKFLOW_SETTING: "issue"})
                command.assert_not_called()
        with patch.object(subprocess, "run") as command:
            # Only the local openssl validation may run; provisioning cannot start.
            command.return_value = subprocess.CompletedProcess([], 0)
            with self.assertRaisesRegex(SystemExit, "reviewed TEST policy"):
                policy.publish(self.env("test") | {policy.WORKFLOW_SETTING: "directory,issue",
                               "REVIEWED_OAUTH_ACCESS": "read", "REVIEWED_OAUTH_WORKFLOW_PERMISSIONS": "directory"})
            command.assert_called_once()
            self.assertEqual("openssl", command.call_args.args[0][0])
    def test_billee_cutover_inventory_and_fence(self):
        env = self.env("test") | {"REVIEWED_MCP_WIRE_VERSION": "2",
             "APPSETTING_KV_STORAGETABLEOPTIONS__KEY": "fixture-key", "AZURE_STORAGE_CONNECTION_STRING": "other"}
        with patch.object(policy, "manifest_version", return_value=2), patch.object(policy, "fence_closed", return_value=True):
            with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout='{"count":0,"next":{}}')) as command:
                policy.guard_billee_cutover(env)
                self.assertEqual(1, command.call_count)
                for call in command.call_args_list:
                    self.assertNotIn("fixture-key", call.args[0])
                    self.assertEqual("fixture-key", call.kwargs["env"]["AZURE_STORAGE_KEY"])
                    self.assertNotIn("AZURE_STORAGE_CONNECTION_STRING", call.kwargs["env"])
                argv = command.call_args.args[0]
                self.assertEqual("CustomerDisablement", argv[argv.index("--table-name") + 1])
                self.assertNotIn("--filter", argv)
                self.assertEqual("query", argv[3])
                for valid_table in ("InvoiceDraft", "InvoiceIssueOperation", "Billee"):
                    self.assertNotIn(valid_table, argv)
            for body in ('{"count":1,"next":{}}','{"count":0,"next":{"next":"a"}}','{"count":0}','bad'):
                with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout=body)) as command:
                    with self.assertRaises(SystemExit):
                        policy.guard_billee_cutover(env)
                    command.assert_called_once()
        with patch.object(policy, "manifest_version", return_value=2), patch.object(policy, "fence_closed", return_value=False), patch.object(subprocess, "run") as command:
            with self.assertRaises(SystemExit):
                policy.guard_billee_cutover(env)
            command.assert_not_called()

    def test_static_manifest_versions_and_policy(self):
        with tempfile.TemporaryDirectory() as directory:
            manifest = Path(directory) / "wire.json"
            self.assertEqual(1, policy.manifest_version(manifest))
            manifest.write_text('{"billeeWireVersion":2,"privatePersistenceVersion":1}')
            self.assertEqual(2, policy.manifest_version(manifest))
            for bad in ('{"billeeWireVersion":1}','{"billeeWireVersion":"2"}','{"billeeWireVersion":true}',
                        '{"billeeWireVersion":2}', '{"billeeWireVersion":2,"privatePersistenceVersion":2}',
                        '{"billeeWireVersion":2,"privatePersistenceVersion":true}',
                        '{"billeeWireVersion":2,"privatePersistenceVersion":"1"}',
                        '{"billeeWireVersion":2,"privatePersistenceVersion":1,"x":0}','[]'):
                manifest.write_text(bad)
                with self.assertRaises(SystemExit):
                    policy.manifest_version(manifest)
        for version in (1, 2):
            env = self.env("test") | {"REVIEWED_MCP_WIRE_VERSION": str(version)}
            for grants in ("", "directory", "issue"):
                self.assertEqual(grants, policy.workflow_permissions(env | {policy.WORKFLOW_SETTING: grants}))
            wrong = "billees" if version == 1 else "customers"
            with self.assertRaises(SystemExit):
                policy.workflow_permissions(env | {policy.WORKFLOW_SETTING: wrong})
        with patch.object(policy, "manifest_version", return_value=2):
            with self.assertRaises(SystemExit):
                policy.reviewed_version(self.env("test"), publishing=True)

    def test_drain_uses_prior_token_lifetime_and_finite_timeout(self):
        self.assertEqual(1860, policy.fence_wait_seconds({}))
        self.assertEqual(3660, policy.fence_wait_seconds({policy.TOKEN_TTL:"3600", policy.FENCE_TIME:"00:01:00"}))
        for invalid in ({policy.FENCE_TIME:"-1"}, {policy.TOKEN_TTL:"3601"}, {policy.FENCE_TIME:"invalid"}):
            with self.assertRaises(SystemExit):
                policy.fence_wait_seconds(invalid)

    def test_deployed_identity_requires_exact_version_and_commit(self):
        for body, expected in (
            ({"status":"ready","commit":"a"*40,"billeeWireVersion":2,"privatePersistenceVersion":1}, (2,"a"*40)),
            ({"status":"ready","commit":"a"*40,"billeeWireVersion":2}, None),
            ({"status":"ready","commit":"a"*40,"billeeWireVersion":2,"privatePersistenceVersion":2}, None),
            ({"status":"ready","commit":"a"*40,"billeeWireVersion":2,"privatePersistenceVersion":True}, None),
            ({"status":"ready","commit":"a"*40}, (1,"a"*40)),
            ({"status":"ready","commit":"a"*40,"billeeWireVersion":"2"}, None),
            ({"status":"starting","commit":"a"*40}, None),
            ({"status":"ready","commit":"bad"}, None),
        ):
            with patch.object(policy, "public_response", return_value=(200,body)):
                self.assertEqual(expected, policy.deployed_identity("prod"))

    def test_an_ordinary_legacy_publisher_cannot_downgrade_or_reopen_an_interrupted_cutover(self):
        for stage in ("test", "prod"):
            for observed, fence, allowed in (
                ((1, "a" * 40), {}, True),
                ((2, "a" * 40), {}, False),
                (None, {}, False),
                ((1, "a" * 40), {policy.FENCE: "true"}, False),
            ):
                with self.subTest(stage=stage, observed=observed, fence=fence):
                    with patch.object(policy, "deployed_identity", return_value=observed), \
                            patch.object(policy, "fence_settings", return_value=fence), \
                            patch.object(subprocess, "run") as writes:
                        if allowed:
                            policy.require_legacy_predecessor(self.env(stage))
                        else:
                            with self.assertRaises(SystemExit):
                                policy.require_legacy_predecessor(self.env(stage))
                        writes.assert_not_called()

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

    def test_one_application_is_sufficient_and_all_registered_apps_support_signup(self):
        for stage in ("test", "prod"):
            env = self.env(stage)
            extra = env.pop("IDENTITY_ADDITIONAL_APPLICATION_IDS")
            single = policy.user_settings(env)
            self.assertEqual(single[APPS + "0"], env["IDENTITY_APPLICATION_ID"])
            self.assertNotIn(APPS + "1", single)
            self.assertEqual(single, policy.user_settings(env | {"IDENTITY_ADDITIONAL_APPLICATION_IDS": ""}))
            multi = policy.user_settings(env | {"IDENTITY_ADDITIONAL_APPLICATION_IDS": extra})
            self.assertEqual(multi, single | {APPS + "1": extra})
            self.assertFalse(any("SELFREGISTRATION" in key for key in multi))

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

    def test_wrong_target_stops_preparation_and_publication_before_any_command(self):
        for stage, other in (("test", "prod"), ("prod", "test")):
            for mode in ("disabled", "read-draft"):
                env = self.env(stage) | self.credentials | {"MCP_OAUTH_ACCESS": mode}
                for mismatch in ({"AZURE_RESOURCE_GROUP": "rg-niobium-invoicing-" + other},
                                 {"AZURE_RESOURCE_GROUP": ""}, {"CUSTOM_DOMAIN_NAME": policy.HOSTS[other]},
                                 {"AZURE_ENV_NAME": "dev"}):
                    for action in (policy.prepare, policy.publish):
                        with self.subTest(stage=stage, mode=mode, mismatch=mismatch, action=action.__name__):
                            with patch.object(subprocess, "run") as run:
                                with self.assertRaisesRegex(SystemExit, "deployment target"):
                                    action(env | mismatch)
                                run.assert_not_called()

    def test_provisioning_reconciles_only_owned_authorization_settings(self):
        for stage in ("test", "prod"):
            env = self.env(stage)
            credentials = policy.oauth_settings(env, policy.digest(self.credentials), self.reference(stage))
            before = policy.user_settings(env) | credentials
            env.pop("IDENTITY_ADDITIONAL_APPLICATION_IDS")
            if stage == "prod":
                del env["IDENTITY_EXCHANGE_RESOURCE"], env["IDENTITY_EXCHANGE_CLIENT_ID"]
            after = policy.user_settings(env) | (credentials if stage == "test" else {})
            enabled = "INVOICEMCPOAUTHOPTIONS__ENABLED"
            after[OAUTH + "ENABLED"] = "true" if stage == "test" else "false"
            current = {k.removeprefix("APPSETTING_"): v for k, v in (before | after).items()}
            pilot = "INVOICEIDENTITYBINDINGOPTIONS__BINDINGS__0__IDENTITYSUBJECTID"
            current[pilot] = str(uuid4())
            current["OTHER_SETTING"] = "unrelated"
            snapshot = current.copy()
            removed = []
            apply = False

            def run(args, **kwargs):
                self.assertTrue(kwargs["capture_output"])
                self.assertIn(env["AZURE_RESOURCE_GROUP"], args)
                self.assertIn("niobiuminvoicing-func-" + stage, args)
                self.assertNotIn(env["IDENTITY_APPLICATION_ID"], str(args))
                if "delete" in args:
                    self.assertEqual("none", args[args.index("--output") + 1])
                    batch = args[args.index("--setting-names") + 1:]
                    removed.append(batch)
                    if apply:
                        for key in batch:
                            del current[key]
                    return subprocess.CompletedProcess(args, 0)
                query = args[-1]
                entries = list(current) if query == "[].name" else [
                    {"name": name, "value": value} for name, value in current.items()
                    if name in json.loads(query.split("`")[1])]
                return subprocess.CompletedProcess(args, 0, stdout=json.dumps(entries))

            with patch.object(subprocess, "run", side_effect=run):
                with self.assertRaisesRegex(SystemExit, "deployment target"):
                    policy.reconcile_authorization(env | {"AZURE_RESOURCE_GROUP": "wrong"}, after)
                for bad in ({enabled: "wrong"}, {"InvoiceIdentityOptions:Applications:1": "alias"},
                            {"INVOICEIDENTITYOPTIONS__UNKNOWN": "unknown"}):
                    current = snapshot | bad
                    with self.assertRaises(SystemExit):
                        policy.reconcile_authorization(env, after)
                current = snapshot.copy()
                del current[enabled]
                with self.assertRaises(SystemExit):
                    policy.reconcile_authorization(env, after)
                self.assertFalse(removed)
                current = snapshot.copy()
                with self.assertRaisesRegex(SystemExit, "after removal"):
                    policy.reconcile_authorization(env, after)
                apply = True
                policy.reconcile_authorization(env, after)
                policy.reconcile_authorization(env, after)
                self.assertEqual(2, len(removed))
                retired = {pilot, "INVOICEIDENTITYOPTIONS__APPLICATIONS__1"}
                if stage == "prod":
                    retired.update(("INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE",
                                    "IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__0",
                                    "IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT"))
                    retired.update(k.removeprefix("APPSETTING_") for k in credentials if k.startswith(CLIENT))
                self.assertEqual(sorted(retired), removed[-1])
                self.assertEqual({k: v for k, v in snapshot.items() if k not in retired}, current)

    def package_coordinates(self, env, directory):
        # The inactive custody publisher is exercised before it replaces the
        # active predecessor. Every package has its real synthetic manifest,
        # exact source, publisher and run coordinates.
        if not hasattr(policy, "create_manifest"):
            return env
        return env | dict(REVIEWED_RELEASE_PUBLISHER_SHA="b"*40, SourceRevisionId="a"*40,
                          GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1", RUNNER_TEMP=directory,
                          APPSETTING_SERVICE_VERSION="1.0.123")

    @staticmethod
    def write_test_package(args):
        if "--output-path" not in args:
            return
        path = Path(args[args.index("--output-path")+1])
        from test_release_custody import make_archive
        make_archive(path)

    def test_only_a_digest_and_versioned_reference_reach_azd(self):
        for stage, layout in (("test", "true"), ("prod", "false")):
            with tempfile.TemporaryDirectory() as directory, ExitStack() as stack:
                binding = Path(directory) / "binding"
                if hasattr(policy,"ITEM_LAYOUT_BINDING"):
                    stack.enter_context(patch.object(policy, "ITEM_LAYOUT_BINDING", binding))
                if hasattr(policy, "require_compiled_item_layout"):
                    stack.enter_context(patch.object(policy, "require_compiled_item_layout"))
                    stack.enter_context(patch.object(policy,"verified_layout_azd",return_value="azd"))
                    stack.enter_context(patch.object(policy,"provision_layout_compiler",return_value=nullcontext("/synthetic/bound-bicep")))
                    if hasattr(policy,"observed_storage_identity"):
                        stack.enter_context(patch.object(policy,"observed_storage_identity",return_value=("historical-unmarked","a"*40,"b"*40,"123","1")))
                env = self.package_coordinates(self.env(stage, layout), directory)
                reference = self.reference(stage)
                if stage == "test":
                    env.update(REVIEWED_OAUTH_ACCESS="read", REVIEWED_CLIENT_DIGEST=policy.digest(self.credentials),
                               REVIEWED_KEY_REFERENCE=reference)
                    with self.assertRaises(SystemExit):
                        policy.publish(env | {"REVIEWED_OAUTH_ACCESS": "disabled"})
                else:
                    env.update(self.credentials)
                commands = []
                prepared_package = []

                def run(args, **kwargs):
                    if args[0] == "openssl":
                        return subprocess.CompletedProcess(args, 0)
                    commands.append(args[1])
                    if args[1] == "provision" and hasattr(policy,"ITEM_LAYOUT_BINDING"):
                        self.assertEqual(stage + ":" + layout, binding.read_text())
                    else:
                        self.assertFalse(binding.exists())
                    projected = kwargs["env"]
                    for value in self.credentials.values():
                        self.assertNotIn(value, projected.values())
                    if args[1] == "package" and hasattr(policy, "clean_build_environment"):
                        self.assertFalse(any(name.startswith(("APPSETTING_", "MCP_OAUTH_", "TEST_", "ACTIONS_ID_TOKEN_", "REVIEWED_")) for name in projected))
                        self.assertNotIn("USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES", projected)
                        self.assertEqual(env["SourceRevisionId"],projected["SourceRevisionId"])
                        self.assertEqual(env["REVIEWED_RELEASE_PUBLISHER_SHA"],projected["RELEASE_PUBLISHER_SHA"])
                        self.assertNotEqual(env.get("HOME"),projected["HOME"])
                    else:
                        self.assertEqual(policy.digest(self.credentials), projected[CLIENT + "CLIENTSECRETSHA256"])
                        self.assertIn(reference, projected[OAUTH + "SIGNINGKEY"])
                    if args[1] == "package":
                        self.write_test_package(args)
                        if "--output-path" in args:
                            prepared_package.append(Path(args[args.index("--output-path")+1]))
                    if args[1] == "deploy" and prepared_package:
                        self.assertEqual(prepared_package[0], Path(args[args.index("--from-package")+1]))
                    return subprocess.CompletedProcess(args, 0)

                def check_access(actual, projected):
                    self.assertEqual(["package", "provision"], commands)
                    self.assertEqual(env, actual)
                    self.assertIn(APPS + "0", projected)
                    commands.append("reconcile")

                stack.enter_context(patch.object(policy, "reconcile_authorization", side_effect=check_access))
                # Existing mocked publisher path observes the exact fixture
                # value; dedicated layout tests exercise the actual readback.
                if hasattr(policy,"read_existing_item_layout"):
                    stack.enter_context(patch.object(policy, "read_existing_item_layout", return_value=layout))
                vault = stack.enter_context(patch.object(policy, "signing_reference", return_value=reference))
                stack.enter_context(patch.object(subprocess, "run", side_effect=run))
                stack.enter_context(patch.object(policy, "require_legacy_predecessor"))
                custody = None
                if hasattr(policy, "create_manifest"):
                    stack.enter_context(patch("release_custody.read_worker_metadata",return_value=immutable_metadata(release_custody,"a"*40,"b"*40,"123","1")))
                    custody = stack.enter_context(patch.object(policy, "AzureCustody"))
                    stack.enter_context(patch.object(policy, "verify_release_item_layout"))
                    if hasattr(policy,"require_writer_compatibility"):
                        stack.enter_context(patch.object(policy,"verify_running_writer_contract"))
                    stack.enter_context(patch.object(policy, "await_evidence"))
                    def retain(manifest, path):
                        self.assertEqual(["package", "provision", "reconcile"], commands)
                        self.assertEqual(prepared_package[0], path)
                        manifest.verify_file(path)
                        self.assertEqual(manifest.source, "a"*40)
                        self.assertEqual(manifest.publisher, "b"*40)
                        commands.append("custody")
                    custody.return_value.retain.side_effect = retain
                policy.publish(env)
                self.assertEqual(1 if stage == "prod" else 0, vault.call_count)
                if custody:
                    self.assertEqual(["package", "provision", "reconcile", "custody", "deploy"], commands)
                    recorded = json.loads((Path(directory)/"release-package-receipt.json").read_text())
                    self.assertEqual(recorded["source"], "a"*40)
                    self.assertNotIn(self.credentials["MCP_OAUTH_SIGNING_KEY"], json.dumps(recorded))
                else:
                    self.assertEqual(["package", "provision", "reconcile", "deploy"], commands)

    def test_disabled_production_still_has_the_required_platform_verifier(self):
        production = WORKFLOW.read_text().split("\n  prod:")[1]
        key = "APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY"
        match = re.search(r"^          " + key + r": '([^']+)'$", production, re.MULTILINE)
        self.assertIsNotNone(match)
        with tempfile.TemporaryDirectory() as directory, ExitStack() as stack:
            if hasattr(policy,"ITEM_LAYOUT_BINDING"):
                stack.enter_context(patch.object(policy, "ITEM_LAYOUT_BINDING", Path(directory) / "binding"))
            if hasattr(policy, "require_compiled_item_layout"):
                stack.enter_context(patch.object(policy, "require_compiled_item_layout"))
                stack.enter_context(patch.object(policy,"verified_layout_azd",return_value="azd"))
                stack.enter_context(patch.object(policy,"provision_layout_compiler",return_value=nullcontext("/synthetic/bound-bicep")))
                if hasattr(policy,"observed_storage_identity"):
                    stack.enter_context(patch.object(policy,"observed_storage_identity",return_value=("historical-unmarked","a"*40,"b"*40,"123","1")))
            minimal = self.package_coordinates({"AZURE_ENV_NAME": "prod", "AZURE_RESOURCE_GROUP": "rg-niobium-invoicing-prod",
                       "CUSTOM_DOMAIN_NAME": policy.HOSTS["prod"], key: match[1]}, directory)
            def run(args, **kwargs):
                if args[1] == "package":
                    self.write_test_package(args)
                projected = kwargs["env"]
                if args[1] == "package" and hasattr(policy,"clean_build_environment"):
                    self.assertNotIn(key,projected)
                else:
                    self.assertEqual(match[1], projected[key])
                self.assertNotIn(APPS + "0", projected)
                self.assertNotIn(OAUTH + "ENABLED", projected)
                return subprocess.CompletedProcess(args, 0)
            observed = stack.enter_context(patch.object(subprocess, "run", side_effect=run))
            stack.enter_context(patch.object(policy, "reconcile_authorization"))
            if hasattr(policy,"read_existing_item_layout"):
                stack.enter_context(patch.object(policy, "read_existing_item_layout", return_value="false"))
            stack.enter_context(patch.object(policy, "require_legacy_predecessor"))
            if hasattr(policy, "create_manifest"):
                stack.enter_context(patch("release_custody.read_worker_metadata",return_value=immutable_metadata(release_custody,"a"*40,"b"*40,"123","1")))
                fake = stack.enter_context(patch.object(policy, "AzureCustody"))
                stack.enter_context(patch.object(policy, "verify_release_item_layout"))
                if hasattr(policy,"require_writer_compatibility"):
                    stack.enter_context(patch.object(policy,"verify_running_writer_contract"))
                stack.enter_context(patch.object(policy, "await_evidence"))
            policy.publish(minimal)
            self.assertTrue(observed.called)
            if hasattr(policy, "create_manifest"):
                fake.return_value.retain.assert_called_once()
                self.assertTrue((Path(directory)/"release-package-receipt.json").is_file())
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
        self.assertIn("needs: publisher", prepare)
        successor = "\n  manual-prod:\n" in workflow
        for job in (prepare, deploy, candidate, trusted):
            self.assertIn("actions: read", job)
            self.assertNotIn("deployments:", job)
            expected_environment = ("    environment:\n      name: test\n      deployment: false\n"
                                    if successor and job != deploy else "    environment: test\n")
            self.assertIn(expected_environment, job)
            step = job.split("verifyTestRun", 1)[0].rsplit("\n      - ", 1)[-1]
            self.assertIn("uses: actions/github-script@", step)
            self.assertNotIn("if:", step)
            self.assertLess(job.index("verifyTestRun"), job.index("azure/login@"))
        self.assertLess(deploy.index("ref: ${{ needs.publisher.outputs.main }}"), deploy.index("verifyTestRun"))
        self.assertLess(deploy.index("verifyTestRun"), deploy.index("ref: ${{ github.sha }}"))
        self.assertLess(deploy.index("ref: ${{ github.sha }}"), deploy.index("azure/login@"))
        self.assertIn("*check_test_publisher", candidate)
        self.assertLess(candidate.index("verifyTestRun"), candidate.index("ref: ${{ github.sha }}"))
        self.assertIn("Record the shared TEST Azure identity", prepare)
        self.assertNotIn("INVOICING-EXCHANGE-TEST-SIGN-INS", workflow)
        self.assertNotIn("keyvault", candidate)
        self.assertNotIn("python scripts/test-resources.py configure", candidate)
        self.assertNotIn("azd ", candidate)
        for name in ("TEST_IDENTITY_LOGIN_READ_SAS", "EMAIL_REGISTRATION_APP_IDS", "test-runner",
                     "REQUIRED_IDENTITY_ADDITIONAL_APPLICATION_IDS"):
            self.assertNotIn(name, workflow)
        for job in (prepare, deploy, candidate, trusted, production):
            for name in ("AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_SUBSCRIPTION_ID"):
                self.assertIn("vars." + name + " || secrets." + name, job)
        for runner in (trusted, candidate):
            self.assertIn("TEST_NOTIFICATION_RECIPIENT: ${{ secrets.TEST_NOTIFICATION_RECIPIENT }}", runner)
        self.assertEqual(1, workflow.count("infra/test-login-reader.bicep"))
        self.assertIn("az deployment group create --resource-group rg-niobium-identity-test", prepare)
        self.assertLess(prepare.index("verifyTestRun"), prepare.index("infra/test-login-reader.bicep"))
        reader = (ROOT / "infra/test-login-reader.bicep").read_text()
        for expected in ("deployer().objectId", "76199698-9eea-4c19-bc75-cec21354c6b6",
                         "scope: login", "name: 'Login'", "name: 'niobiumidentitystdtest'",
                         "resourceGroup().name == 'rg-niobium-identity-test'"):
            self.assertIn(expected, reader)
        self.assertEqual(1, reader.count("roleAssignments@"))
        self.assertIn("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS:", candidate)
        self.assertIn("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS:", trusted)
        self.assertNotIn("steps.source.outputs.available", trusted)
        self.assertIn("ref: ${{ needs.publisher.outputs.main }}", prepare)
        self.assertIn("needs: [publisher, prepare]", deploy)
        self.assertIn("needs: [publisher, prepare, deploy-test]", candidate)
        self.assertIn("TEST_OAUTH_VERIFICATION: discovery", candidate)
        self.assertIn("TEST_OAUTH_VERIFICATION: interactive", trusted)
        self.assertIn("ref: ${{ steps.source.outputs.sha }}", trusted)
        self.assertIn("github.event.pull_request.merged == true", production)
        if "scripts/read-only-fixture.py" in production:
            self.assertIn("READONLY_AZURE_SUBSCRIPTION_ID:", production)
            self.assertIn("READONLY_AZURE_TENANT_ID:", production)
            self.assertIn("--require-fixture", (ROOT/"scripts/read-only-fixture.py").read_text())
        else:
            self.assertIn("--require-fixture", production)
        for secret in self.credentials:
            self.assertNotIn("secrets." + secret, deploy + candidate + verify)
            self.assertIn("secrets." + secret, prepare)
            self.assertIn("secrets." + secret, production)
        self.assertNotIn("secrets.MCP_OAUTH_SIGNING_KEY", trusted)
        self.assertIn("secrets.MCP_OAUTH_CLIENT_SECRET", trusted)
        self.assertNotIn("secrets.TEST_INVOICE_TOKEN", prepare + candidate + trusted)
        self.assertIn("secrets.TEST_INVOICE_TOKEN", production)
        self.assertIn("vars.TEST_INVOICE_BILLER", prepare)
        self.assertIn("vars.TEST_INVOICE_ID", prepare)
        if "scripts/read-only-fixture.py" in production:
            normal_prod=production.split("\n  manual-source:",1)[0]
            manual_prod=workflow.split("\n  manual-prod:",1)[1]
            for job in (normal_prod,manual_prod):
                self.assertIn("secrets.TEST_INVOICE_BILLER", job)
                self.assertIn("secrets.TEST_INVOICE_ID", job)
                self.assertNotIn("vars.TEST_INVOICE_BILLER", job)
                self.assertNotIn("vars.TEST_INVOICE_ID", job)
        else:
            self.assertIn("vars.TEST_INVOICE_BILLER", production)
            self.assertIn("vars.TEST_INVOICE_ID", production)
        self.assertIn("TEST_INVOICE_BILLER: ${{ needs.prepare.outputs.biller }}", candidate)
        self.assertIn("TEST_INVOICE_ID: ${{ needs.prepare.outputs.invoice }}", candidate)
        for job in (deploy, production):
            publish = job.split("- name: Publish\n")[1].split("run: python3 scripts/deployment_identity.py publish")[0]
            self.assertNotRegex(publish, r"(?:vars|secrets)\.TEST_")
            if job == production:
                self.assertEqual(set(self.inputs), set(re.findall(r"vars\.((?:IDENTITY_|MCP_|EMAIL_)\w+)", publish)))
            else:
                self.assertEqual(set(self.inputs), set(re.findall(r"^          ((?:IDENTITY_|MCP_|EMAIL_)\w+):", publish, re.M)))

    def test_jobs_share_one_public_configuration_after_preparation(self):
        before, body = WORKFLOW.read_text().split("\n  deploy-test:")
        deploy, rest = body.split("\n  test:")
        candidate, trusted = rest.split("\n  trusted-test:")
        trusted = trusted.split("\n  prod:")[0]
        prepared = before.split("\n  prepare:")[1]
        shared_inputs = {"AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_SUBSCRIPTION_ID", "IDENTITY_EXCHANGE_RESOURCE"}
        item_layout = "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES"
        if hasattr(policy, "ITEM_LAYOUT_INPUT"):
            self.assertEqual(item_layout, policy.ITEM_LAYOUT_INPUT)
            self.assertEqual(shared_inputs, set(re.findall(r"vars\.(\w+)", deploy + candidate + trusted)))
            self.assertNotIn("vars."+item_layout, prepared+deploy)
            self.assertIn("item-layout: ${{ steps.registration.outputs.item-layout }}", prepared)
            self.assertIn("predecessor-identity: ${{ steps.registration.outputs.predecessor-identity }}", prepared)
            publish=deploy.split("- name: Publish\n",1)[1].split("run: python3 scripts/deployment_identity.py publish",1)[0]
            self.assertIn("REVIEWED_ITEM_LAYOUT_VALUE: ${{ needs.prepare.outputs.item-layout }}",publish)
            self.assertIn("REVIEWED_PREDECESSOR_IDENTITY: ${{ needs.prepare.outputs.predecessor-identity }}",publish)
        else:
            self.assertEqual(shared_inputs, set(re.findall(r"vars\.(\w+)", deploy + candidate + trusted)))
        sources = dict(re.findall(r"^      ([a-z-]+): \$\{\{ vars\.(\w+) \}\}", prepared, re.M))
        self.assertEqual(set(self.inputs) - {"MCP_OAUTH_ACCESS", "MCP_OAUTH_WORKFLOW_PERMISSIONS", "MCP_OAUTH_TEST_SIGNED_CHATGPT", "IDENTITY_EXCHANGE_RESOURCE"} |
                         {"TEST_INVOICE_BILLER", "TEST_INVOICE_ID", "AZURE_LOCATION", "AZURE_RESOURCE_GROUP"},
                         set(sources.values()))
        resource = "${{ vars.IDENTITY_EXCHANGE_RESOURCE }}"
        self.assertNotIn("exchange-resource:", prepared)
        self.assertNotIn("needs.prepare.outputs.exchange-resource", body)
        for job in (prepared, deploy):
            self.assertIn("PUBLISHER_EXCHANGE_RESOURCE: " + resource, job)
            self.assertIn("\n          IDENTITY_EXCHANGE_RESOURCE: " + resource, job)
        self.assertIn("REQUIRED_IDENTITY_EXCHANGE_RESOURCE: " + resource, deploy)
        for job in (candidate, trusted):
            self.assertIn("TEST_IDENTITY_EXCHANGE_RESOURCE: " + resource, job)
            self.assertLess(job.index("*check_test_publisher"), job.index("azure/login@"))
        for output, field in sources.items():
            expression = "${{ needs.prepare.outputs." + output + " }}"
            self.assertIn(field + ": " + expression, deploy)
            if field.startswith(("IDENTITY_EXCHANGE_", "TEST_INVOICE_")) or field in (
                    "IDENTITY_APPLICATION_ID", "IDENTITY_ADDITIONAL_APPLICATION_IDS", "AZURE_RESOURCE_GROUP"):
                for verifier in (candidate, trusted):
                    self.assertIn(field + ": " + expression, verifier)
        self.assertIn("MCP_OAUTH_WORKFLOW_PERMISSIONS: ${{ vars.MCP_OAUTH_WORKFLOW_PERMISSIONS }}", prepared)
        self.assertIn("workflow-permissions: ${{ steps.registration.outputs.workflow-permissions }}", prepared)
        if hasattr(policy, "signed_client_enabled"):
            self.assertIn("MCP_OAUTH_TEST_SIGNED_CHATGPT: ${{ vars.MCP_OAUTH_TEST_SIGNED_CHATGPT }}", prepared)
            self.assertIn("signed-chatgpt: ${{ steps.registration.outputs.signed-chatgpt }}", prepared)
            signed = "${{ needs.prepare.outputs.signed-chatgpt }}"
            self.assertIn("MCP_OAUTH_TEST_SIGNED_CHATGPT: " + signed, deploy)
            self.assertIn("REVIEWED_OAUTH_TEST_SIGNED_CHATGPT: " + signed, deploy)
            for verifier in (candidate, trusted):
                self.assertIn("TEST_MCP_OAUTH_SIGNED_CHATGPT: " + signed, verifier)
        permission = "${{ needs.prepare.outputs.workflow-permissions }}"
        self.assertIn("MCP_OAUTH_WORKFLOW_PERMISSIONS: " + permission, deploy)
        self.assertIn("REVIEWED_OAUTH_WORKFLOW_PERMISSIONS: " + permission, deploy)
        for verifier in (candidate, trusted):
            self.assertIn("TEST_MCP_OAUTH_WORKFLOW_PERMISSIONS: " + permission, verifier)
        # A saved plugin may remain configured while OAuth is disabled.
        # Only the trusted, enabled runner gets the complete client.
        gate = "(needs.prepare.outputs.access == 'read' || needs.prepare.outputs.access == 'read-draft')"
        for suffix, value in (("CLIENT_ID", "needs.prepare.outputs.client"),
                              ("CALLBACK", "needs.prepare.outputs.callback"),
                              ("CLIENT_SECRET", "secrets.MCP_OAUTH_CLIENT_SECRET")):
            key = "TEST_MCP_OAUTH_" + suffix
            self.assertNotIn(key + ":", candidate)
            self.assertIn(key + ": ${{ " + gate + " && " + value + " || '' }}", trusted)
        self.assertIn("publisher-fingerprint: ${{ steps.principals.outputs.fingerprint }}", prepared)
        self.assertLess(deploy.index("PREPARED_PUBLISHER"), deploy.index("azure/login@"))
        self.assertLess(trusted.index("*check_test_publisher"), trusted.index("azure/login@"))
        self.assertLess(trusted.index("PREPARED_DIGEST"), trusted.index("azure/login@"))


    def test_publisher_and_client_cannot_change_between_jobs(self):
        workflow = WORKFLOW.read_text()

        def execute(title, settings, success):
            step = workflow.split("name: " + title, 1)[1]
            script = textwrap.dedent(step.split("run: |" + "\n", 1)[1].split("\n          PY\n", 1)[0]) + "\nPY\n"
            result = subprocess.run(["bash", "-e"], input=script, text=True, capture_output=True, env=settings)
            self.assertEqual(success, result.returncode == 0, result.stderr)
            for value in settings.values():
                self.assertNotIn(value, result.stdout + result.stderr)

        identity = {field: str(uuid4()) for field in
                    ("PUBLISHER_CLIENT", "PUBLISHER_TENANT", "PUBLISHER_SUBSCRIPTION")}
        identity["PUBLISHER_EXCHANGE_RESOURCE"] = "https://masked.example.invalid/api"
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "outputs"
            execute("Record the shared TEST Azure identity",
                    identity | {"GITHUB_OUTPUT": str(output)}, True)
            self.assertNotIn(identity["PUBLISHER_EXCHANGE_RESOURCE"], output.read_text())
            fingerprint = output.read_text().strip().split("=", 1)[1]
        protected = identity | {"PREPARED_PUBLISHER": fingerprint}
        title = "Check the protected TEST publisher before Azure login"
        execute(title, protected, True)
        execute(title, protected | {"PUBLISHER_EXCHANGE_RESOURCE": "https://masked.example.invalid/changed"}, False)
        for field in protected:
            execute(title, protected | {field: str(uuid4())}, False)

        client = {"TEST_MCP_OAUTH_CLIENT_SECRET": self.credentials["MCP_OAUTH_CLIENT_SECRET"],
                  "PREPARED_DIGEST": policy.digest(self.credentials)}
        title = "Confirm the interactive client secret still matches the prepared registration"
        execute(title, client, True)
        execute(title, client | {"TEST_MCP_OAUTH_CLIENT_SECRET": "rotated-secret"}, False)

