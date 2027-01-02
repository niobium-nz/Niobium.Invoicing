"""Pure mocked contract for the fixed predecessor compiler and toolchain safety.

The actual repository tests may run this only after the coupled publisher,
custody, package verifier and workflow sources have been independently read
and staged together. No test here reaches Azure, GitHub or a real record.
"""
from contextlib import ExitStack, nullcontext
import importlib.util
import json
import re
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[1]
SETTING = "BillingOptions__UseBillerScopedItemsForNewInvoices"
INPUT = "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES"
RAW = "${{ steps.item-layout.outputs.value }}"
DECLARED = "${{ vars.USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES }}"


def _load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    # dataclass introspection needs its named module during execution.
    with patch.dict(sys.modules, {name: module}):
        spec.loader.exec_module(module)
    return module


def _publisher(name, path, custody):
    with patch.dict(sys.modules, {"release_custody": custody}):
        return _load(name, path)


def selected_modules(root):
    stage = root / ".github/reviewed-pipelines"
    staged_helper,staged_workflow=stage/"deployment_identity.py",stage/"azure-deploy.yml"
    if staged_helper.is_file()!=staged_workflow.is_file():
        raise RuntimeError("Incomplete reviewed publisher pair.")
    # Follow the existing paired publisher selection and independently
    # reviewed protected-helper staging. The contract checks below fail if
    # a selected predecessor is missing the fixed predecessor-layout guard; they
    # do not forbid later unrelated helper-only reviewed preparation.
    helper=staged_helper if staged_helper.is_file() else root/"scripts/deployment_identity.py"
    workflow=staged_workflow if staged_workflow.is_file() else root/".github/workflows/azure-deploy.yml"
    staged_custody=stage/"protected/scripts/release_custody.py"
    staged_verifier=stage/"protected/scripts/verify-release-package-only.py"
    active=_load("item_layout_active_custody",root/"scripts/release_custody.py")
    custody=_load("item_layout_selected_custody",staged_custody) if staged_custody.is_file() else active
    verifier=staged_verifier if staged_verifier.is_file() else root/"scripts/verify-release-package-only.py"
    publisher=_publisher("item_layout_selected_publisher",helper,custody)
    prepared=_publisher("item_layout_prepared_publisher",helper,active)
    with patch.dict(sys.modules,{"release_custody":custody}):
        package=_load("item_layout_package_verifier",verifier)
    return publisher,prepared,custody,package,workflow.read_text(encoding="utf-8")


class ItemLayoutContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.policy, cls.prepare_policy, cls.custody, cls.package, cls.workflow = selected_modules(ROOT)

    def rows(self, value, extra=None):
        return json.dumps([{"name":"FictionalUnrelatedSetting","value":False},
                           {"name":SETTING,"value":value}] + (extra or []))

    def test_request_is_fixed_by_tier_and_rejects_any_obsolete_selection(self):
        for stage, expected in (("test", "true"), ("prod", "false")):
            self.assertEqual(expected, self.policy.requested_item_layout({"AZURE_ENV_NAME":stage}))
            for obsolete in (None,"",expected,"false" if expected=="true" else "true",True):
                with self.assertRaisesRegex(SystemExit,"no selectable invoice writer setting"):
                    self.policy.requested_item_layout({"AZURE_ENV_NAME":stage, INPUT:obsolete})
        with self.assertRaises(SystemExit):
            self.policy.requested_item_layout({})

    def test_readback_uses_one_value_projection_and_exact_boolean(self):
        for stage, value in (("test","true"),("prod","false")):
            env={"AZURE_ENV_NAME":stage,"AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-"+stage,
                 "CUSTOM_DOMAIN_NAME":self.policy.HOSTS[stage]}
            with patch.object(self.policy.subprocess,"run",return_value=
                              subprocess.CompletedProcess([],0,stdout=self.rows(value))) as command:
                self.assertEqual(value,self.policy.require_current_item_layout(env))
                command.assert_called_once_with(["az","functionapp","config","appsettings","list",
                    "--resource-group",env["AZURE_RESOURCE_GROUP"],"--name","niobiuminvoicing-func-"+stage,
                    "--only-show-errors","--query","[].{name:name,value:(name=='"+SETTING+"' && value)}",
                    "--output","json"],capture_output=True,text=True,timeout=90)

    def test_invalid_readback_does_not_admit_aliases_or_show_provider_values(self):
        for invalid in (self.rows("true",[{"name":SETTING,"value":"true"}]),
                        self.rows("true",[{"name":SETTING.upper(),"value":False}]),
                        self.rows("true",[{"name":SETTING.replace("__",":"),"value":False}]),
                        self.rows("true",[{"name":"KV_"+SETTING,"value":False}]),
                        json.dumps([{"name":SETTING.upper(),"value":False}]),
                        self.rows(True), self.rows("TRUE"), self.rows(None),
                        self.rows(" true"), self.rows("false\n"),
                        self.rows("true",[{"name":"Other","value":"fictional-sensitive-sentinel"}]),
                        '[{"name":"'+SETTING+'","name":"'+SETTING+'","value":"true"}]',
                        '[{"name":"'+SETTING+'","value":"true","value":"false"}]',
                        '[{"name":"'+SETTING+'","value":"true","extra":false}]',
                        "{}", "[]", "null", "["*2000 + "]"*2000,
                        "x"* (256*1024+1), None):
            with patch.object(self.policy,"app_settings_command",return_value=invalid) as read:
                with self.assertRaises(SystemExit) as exception:
                    self.policy.read_existing_item_layout({})
                self.assertNotIn("fictional-sensitive-sentinel",str(exception.exception))
                read.assert_called_once()
        for fault in (subprocess.TimeoutExpired(["fictional"],1),OSError("fictional-sensitive-sentinel")):
            with patch.object(self.policy,"app_settings_command",side_effect=fault):
                with self.assertRaisesRegex(SystemExit,"^Invalid invoice item writer mode readback\\.$"):
                    self.policy.read_existing_item_layout({})

    def test_different_current_mode_refuses_without_overriding(self):
        for stage, actual in (("test","false"),("prod","true")):
            with patch.object(self.policy,"read_existing_item_layout",return_value=actual) as read:
                with self.assertRaisesRegex(SystemExit,"no cutover"):
                    self.policy.require_current_item_layout({"AZURE_ENV_NAME":stage})
                read.assert_called_once()

    def test_preparation_with_active_custody_checks_before_registration(self):
        p=self.prepare_policy
        with (patch.object(p,"reviewed_version",return_value=2),
              patch.object(p,"user_settings",return_value={}),
              patch.object(p,"access",return_value="read"),
              patch.object(p,"read_existing_item_layout",return_value="false"),
              patch.object(p,"digest") as digest,
              patch.object(p,"signing_reference") as signing,
              patch.object(p,"oauth_settings") as oauth):
            with self.assertRaisesRegex(SystemExit,"no cutover"):
                p.prepare({"AZURE_ENV_NAME":"test"})
            digest.assert_not_called()
            signing.assert_not_called()
            oauth.assert_not_called()

    def test_preparation_rechecks_layout_after_long_compiler_before_signing(self):
        p=self.prepare_policy
        env={"AZURE_ENV_NAME":"test"}
        active=("historical-unmarked","a"*40,"b"*40,"1","1")
        with (TemporaryDirectory() as root,patch.object(p,"ITEM_LAYOUT_BINDING",Path(root)/"binding"),
              patch.object(p,"reviewed_version",return_value=2),patch.object(p,"user_settings",return_value={}),
              patch.object(p,"observed_storage_identity",return_value=active),
              patch.object(p,"read_existing_item_layout",side_effect=["true","false"]),
              patch.object(p,"require_compiled_item_layout") as compile_,patch.object(p,"signing_reference") as sign):
            with self.assertRaisesRegex(SystemExit,"no cutover"):p.prepare(env,active)
            compile_.assert_called_once();sign.assert_not_called()

    def test_actual_prod_publisher_refuses_opposite_layout_before_signing_and_package(self):
        p=self.policy
        env={"AZURE_ENV_NAME":"prod","AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-prod",
             "CUSTOM_DOMAIN_NAME":p.HOSTS["prod"],"SourceRevisionId":"a"*40}
        with (patch.object(p,"reviewed_version",return_value=2),
              patch.object(p,"verified_layout_azd",return_value="azd"),
              patch.object(p,"user_settings",return_value={}),
              patch.object(p,"access",return_value="read"),
              patch.object(p,"observed_storage_identity",return_value=("historical-unmarked","a"*40,"b"*40,"1","1")),
              patch.object(p,"read_existing_item_layout",return_value="true") as read,
              patch.object(p,"digest") as digest,
              patch.object(p,"signing_reference") as signing,
              patch.object(p,"oauth_settings") as oauth,
              patch.object(p.subprocess,"run") as command):
            with self.assertRaisesRegex(SystemExit,"no cutover"):
                p.publish(env)
            read.assert_called_once()
            digest.assert_not_called()
            signing.assert_not_called()
            oauth.assert_not_called()
            command.assert_not_called()

    def test_legacy_and_restored_custody_keep_the_exact_predecessor_setting(self):
        for stage, raw in (("test","true"),("prod","false")):
            for storage in (1,2):
                label="biller-scoped-write" if storage==1 and stage=="test" else "legacy-write"
                with patch.object(self.policy,"read_existing_item_layout",return_value=raw) as read:
                    self.policy.verify_release_item_layout({},SimpleNamespace(environment=stage,storageContract=storage,itemLayout=label))
                    read.assert_called_once_with({})
        with patch.object(self.policy,"read_existing_item_layout",return_value="false"):
            with self.assertRaises(SystemExit):
                self.policy.verify_release_item_layout({},SimpleNamespace(environment="test",storageContract=2,itemLayout="legacy-write"))

    def test_compiler_binding_is_exact_exclusive_and_removed_after_failure(self):
        p = self.policy
        self.assertEqual(Path("infra/.reviewed-item-layout"), p.ITEM_LAYOUT_BINDING)
        with TemporaryDirectory() as directory:
            target = Path(directory) / "binding"
            with patch.object(p, "ITEM_LAYOUT_BINDING", target):
                for stage, value in (("test","true"),("prod","false")):
                    with self.assertRaisesRegex(RuntimeError, "synthetic"):
                        with p.bind_item_layout(stage, value):
                            self.assertEqual(f"{stage}:{value}", target.read_text())
                            raise RuntimeError("synthetic")
                    self.assertFalse(target.exists())
                for stage, value in (("dev", "true"), ("prod", "TRUE"), ("test", None),("test","false"),("prod","true")):
                    with self.assertRaises(SystemExit), p.bind_item_layout(stage, value):
                        self.fail("Invalid input reached provision")
                self.assertFalse(target.exists())
                target.write_text("stale")
                with self.assertRaises(SystemExit), p.bind_item_layout("test", "true"):
                    self.fail("Stale binding reached provision")
                self.assertEqual("stale", target.read_text())
                alias = Path(directory) / "alias"
                alias.symlink_to(target)
                with patch.object(p, "ITEM_LAYOUT_BINDING", alias):
                    with self.assertRaises(SystemExit), p.bind_item_layout("test", "true"):
                        self.fail("Symlink reached provision")
                self.assertTrue(alias.is_symlink())
                self.assertEqual("stale", target.read_text())

    def test_invalid_binding_stops_preparation_and_prod_before_signing(self):
        for stage, p in (("test", self.prepare_policy), ("prod", self.policy)):
            env = {"AZURE_ENV_NAME": stage, "AZURE_RESOURCE_GROUP": "rg-niobium-invoicing-" + stage,
                   "CUSTOM_DOMAIN_NAME": p.HOSTS[stage], "SourceRevisionId": "a"*40}
            with TemporaryDirectory() as directory, ExitStack() as stack:
                if stage == "prod":
                    stack.enter_context(patch.object(p,"verified_layout_azd",return_value="azd"))
                stale = Path(directory) / "stale"
                stale.write_text("existing")
                alias = Path(directory) / "alias"
                alias.symlink_to(stale)
                stack.enter_context(patch.object(p, "reviewed_version", return_value=2))
                stack.enter_context(patch.object(p, "user_settings", return_value={}))
                stack.enter_context(patch.object(p, "access", return_value="read"))
                stack.enter_context(patch.object(p, "read_existing_item_layout", return_value="true" if stage=="test" else "false"))
                stack.enter_context(patch.object(p, "observed_storage_identity", return_value=("historical-unmarked","a"*40,"b"*40,"1","1")))
                signing = stack.enter_context(patch.object(p, "signing_reference"))
                digest = stack.enter_context(patch.object(p, "digest"))
                command = stack.enter_context(patch.object(p.subprocess, "run"))
                for path in (stale, alias, Path(directory) / "missing" / "binding"):
                    with patch.object(p, "ITEM_LAYOUT_BINDING", path), self.assertRaisesRegex(SystemExit, "binding"):
                        if stage == "test":
                            p.prepare(env)
                        else:
                            p.publish(env)
                signing.assert_not_called()
                digest.assert_not_called()
                command.assert_not_called()
                self.assertTrue(alias.is_symlink())
                self.assertEqual("existing", stale.read_text())

    def _test_publish(self, *, stage="test", storage=1, target_storage=1, change=None, legacy_wire=False):
        p=self.policy
        active=("historical-unmarked" if storage==1 else "restored-marked","a"*40,"b"*40,"1","1")
        expected=("historical-unmarked" if target_storage==1 else "restored-marked","c"*40,"d"*40,"2","1")
        layout="true" if stage=="test" else "false"
        env={"AZURE_ENV_NAME":stage,"REVIEWED_ITEM_LAYOUT_VALUE":layout,
             "REVIEWED_PREDECESSOR_IDENTITY":":".join(map(str,active)),
             "REVIEWED_OAUTH_ACCESS":"read", "REVIEWED_OAUTH_WORKFLOW_PERMISSIONS":"",
             "REVIEWED_OAUTH_TEST_SIGNED_CHATGPT":"false", "SourceRevisionId":"c"*40,
             "REVIEWED_RELEASE_PUBLISHER_SHA":"d"*40,"RUNNER_TEMP":"/fictional"}
        manifest=Mock(environment=stage,storageContract=target_storage,
                      itemLayout="biller-scoped-write" if target_storage==1 and stage=="test" else "legacy-write",
                      source="c"*40,run=2,attempt=1,publisher="d"*40)
        events=[]
        with ExitStack() as stack:
            def m(name,**kwargs):
                return stack.enter_context(patch.object(p,name,**kwargs))
            binding = Path(stack.enter_context(TemporaryDirectory())) / "binding"
            stack.enter_context(patch.object(p,"ITEM_LAYOUT_BINDING",binding))
            m("deployment_target",return_value=(stage,"fixture"))
            m("reviewed_version",return_value=2); m("user_settings",return_value={})
            m("access",return_value="read"); m("workflow_permissions",return_value="")
            m("signed_client_enabled",return_value="false"); m("oauth_settings",return_value={})
            m("digest",return_value="fictional")
            m("clean_build_environment",return_value=nullcontext({}))
            m("fence_settings",return_value={}); m("fence_closed",return_value=True)
            m("verified_layout_azd",return_value="azd")
            m("provision_layout_compiler",return_value=nullcontext("/synthetic/bound-bicep"))
            mutated = {"flag":False}
            def compile_(stage_,layout_,env_):
                if change=="during-postpackage-compiler" and "package" in events or change=="during-initial-compiler" and not events:
                    mutated["flag"]=True
                if change=="initial-compiler" or change=="postpackage-compiler" and "package" in events:
                    raise SystemExit("unverified compiler")
            m("require_compiled_item_layout",side_effect=compile_)
            def live(stage_,**kwargs):
                if change=="during-postprovision-health" and "provision" in events and kwargs.get("allow_unavailable"):
                    mutated["flag"]=True
                if "deploy" in events: return expected
                if change=="postpackage-provenance" and "package" in events or change=="custody-provenance" and "custody" in events:
                    return (*active[:3],"9",active[4])
                return active
            m("observed_storage_identity",side_effect=live)
            m("deployed_identity",side_effect=lambda _: (2,"c"*40) if "deploy" in events else (1 if legacy_wire else 2,"a"*40))
            def read(_):
                if mutated["flag"] or change=="initial-flag" or change=="postpackage-flag" and "package" in events or change=="postprovision-flag" and "provision" in events or change=="custody-flag" and "custody" in events:
                    return "false" if layout=="true" else "true"
                return layout
            m("read_existing_item_layout",side_effect=read)
            m("prepare",side_effect=lambda *_:(events.append("signing") or ("fictional","fictional")))
            m("create_manifest",return_value=manifest)
            m("establish_fence",side_effect=lambda _:events.append("fence"));m("guard_billee_cutover")
            m("reconcile_authorization",side_effect=lambda *_:events.append("reconcile"))
            custody=m("AzureCustody");custody.return_value.retain.side_effect=lambda *_:events.append("custody")
            m("write_receipt",side_effect=lambda *_:events.append("receipt"));m("restore_fence")
            stack.enter_context(patch.object(p.tempfile,"TemporaryDirectory",return_value=nullcontext("/fictional")))
            def invoke(args, **kwargs):
                self.assertEqual(stage,args[args.index("--environment")+1])
                self.assertNotIn(INPUT,kwargs["env"])
                if args[1]=="provision":
                    self.assertEqual("/synthetic/bound-bicep",kwargs["env"]["AZD_BICEP_TOOL_PATH"])
                    self.assertEqual(f"{stage}:{layout}",binding.read_text())
                else:
                    self.assertFalse(binding.exists())
                events.append(args[1])
                if args[1]=="package" and change=="stale-binding": binding.write_text("stale")
            stack.enter_context(patch.object(p.subprocess,"run",side_effect=invoke))
            refusal=None
            try:
                p.publish(env)
            except SystemExit as ex:
                refusal=str(ex)
            self.assertEqual(change=="stale-binding",binding.exists())
            return refusal,events

    def test_no_mutation_before_compatibility_and_effective_compiler(self):
        for stage in ("test","prod"):
            for change in ("initial-flag","initial-compiler","postpackage-flag","postpackage-provenance","stale-binding","during-postpackage-compiler"):
                with self.subTest(stage=stage,change=change):
                    refusal,events=self._test_publish(stage=stage,change=change,legacy_wire=True)
                    self.assertIsNotNone(refusal)
                    self.assertNotIn("fence",events);self.assertNotIn("provision",events)
                    self.assertNotIn("signing",events)
            for storage,target in ((1,2),(2,1),(2,2)):
                refusal,events=self._test_publish(stage=stage,storage=storage,target_storage=target,legacy_wire=True)
                self.assertIn("separate reviewed writer transition",refusal)
                self.assertEqual(["package"] if storage==1 else [],events)
            refusal,events=self._test_publish(stage=stage,change="postpackage-compiler",legacy_wire=True)
            self.assertIsNotNone(refusal);self.assertNotIn("fence",events);self.assertNotIn("provision",events);self.assertNotIn("signing",events)

    def test_postprovision_and_custody_drift_refuse_deploy(self):
        for change in ("postprovision-flag","during-postprovision-health","custody-provenance","custody-flag"):
            refusal,events=self._test_publish(change=change)
            self.assertIsNotNone(refusal);self.assertIn("provision",events);self.assertNotIn("deploy",events)
            if change in ("postprovision-flag","during-postprovision-health"):self.assertNotIn("reconcile",events)
            else:self.assertIn("receipt",events)

    def test_matching_same_contract_publish_preserves_stage_and_order(self):
        for stage in ("test","prod"):
            for storage in (1,):
                refusal,events=self._test_publish(stage=stage,storage=storage,target_storage=storage)
                self.assertIsNone(refusal)
                self.assertEqual(["package"]+(["signing"] if stage=="prod" else [])+
                                 ["provision","reconcile","custody","receipt","deploy"],events)

    def test_prepare_checks_compilation_before_any_signing_write(self):
        p=self.policy
        for stage, value in (("test","true"),("prod","false")):
            env = {"AZURE_ENV_NAME":stage}
            with (TemporaryDirectory() as directory,
                  patch.object(p, "ITEM_LAYOUT_BINDING", Path(directory)/"binding"),
                  patch.object(p,"reviewed_version",return_value=2),
                  patch.object(p,"user_settings",return_value={}),
                  patch.object(p,"require_current_item_layout",return_value=value),
                  patch.object(p,"observed_storage_identity",return_value=("historical-unmarked","a"*40,"b"*40,"1","1")),
                  patch.object(p,"require_compiled_item_layout",side_effect=SystemExit("no cutover")) as verify,
                  patch.object(p,"signing_reference") as signing,
                  patch.object(p,"digest") as digest):
                with self.assertRaisesRegex(SystemExit, "no cutover"):
                    p.prepare(env)
                verify.assert_called_once_with(stage, value, env)
                signing.assert_not_called()
                digest.assert_not_called()

    def test_azd_selected_state_is_refused_without_reading_contents_or_compiling(self):
        p=self.policy
        with TemporaryDirectory() as directory, patch.object(p, "LAYOUT_AZD_ROOT", Path(directory)):
            candidate=Path(directory)/"test"
            candidate.mkdir()
            (candidate/".env").write_text("USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES=false")
            with patch.object(p.subprocess,"run") as command, self.assertRaisesRegex(SystemExit,"unshadowed hosted"):
                p.require_compiled_item_layout("test","true",{})
            command.assert_not_called()

    def test_actual_azd_packaging_empty_tier_marker_is_not_an_override(self):
        p=self.policy
        with TemporaryDirectory() as directory, patch.object(p,"LAYOUT_AZD_ROOT",Path(directory)):
            for stage in ("test","prod"):
                p.require_unshadowed_layout_environment(stage)
                path=Path(directory)/stage
                path.mkdir()
                (path/".env").write_bytes(f'AZURE_ENV_NAME="{stage}"\n'.encode())
                (path/".env.lock").write_bytes(b"")
                (path/"config.json").write_bytes(b"{}")
                p.require_unshadowed_layout_environment(stage)
                for wrong in (b'AZURE_ENV_NAME="dev"\n',b'USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES=true\n'):
                    marker=path/".env"; good=marker.read_bytes();marker.write_bytes(wrong)
                    with self.assertRaisesRegex(SystemExit,"unshadowed hosted"):
                        p.require_unshadowed_layout_environment(stage)
                    marker.write_bytes(good)
                (path/"config.json").write_bytes(b'{"pipeline":"unexpected"}')
                with self.assertRaisesRegex(SystemExit,"unshadowed hosted"):
                    p.require_unshadowed_layout_environment(stage)

    def test_new_repository_compiler_configs_require_review_instead_of_silent_override(self):
        import os
        p=self.policy
        original=Path.cwd()
        with TemporaryDirectory() as directory:
            try:
                os.chdir(directory)
                (Path("infra")/"nested").mkdir(parents=True)
                for path in (Path("bicepconfig.json"),Path("infra/nested/bicepconfig.json")):
                    for missing_link in (False,True):
                        if missing_link: path.symlink_to("absent")
                        else: path.write_text("{}")
                        with self.assertRaisesRegex(SystemExit,"default Bicep configuration"):
                            p.require_compiled_item_layout("test","true",{})
                        path.unlink()
            finally:
                os.chdir(original)

    def test_public_module_snapshot_rejects_unreviewed_bytes_and_drops_other_files(self):
        import hashlib
        p=self.policy
        with TemporaryDirectory() as temporary:
            base=Path(temporary)
            compiler=base/"bicep"
            source=base/"public-home/.bicep/br/mcr.microsoft.com"
            folder=source/"synthetic/1$"
            folder.mkdir(parents=True)
            digest=hashlib.sha256()
            for name in ("main.json","manifest","metadata"):
                content=("public-"+name).encode()
                (folder/name).write_bytes(content)
                digest.update(("synthetic/1$/"+name).encode()+b"\0"+hashlib.sha256(content).digest())
            (folder/"unrelated").write_text("not part of the signed input")
            with patch.object(p,"LAYOUT_PUBLIC_MODULES",["synthetic/1$"]), patch.object(p,"LAYOUT_MODULE_SNAPSHOT_SHA256",digest.hexdigest()):
                good=base/"good"
                p.copy_verified_layout_modules(compiler,good)
                target=good/".bicep/br/mcr.microsoft.com/synthetic/1$"
                self.assertEqual({"main.json","manifest","metadata"},{x.name for x in target.iterdir()})
                (folder/"metadata").write_bytes(b"changed")
                with self.assertRaisesRegex(SystemExit,"reviewed public layout module snapshot"):
                    p.copy_verified_layout_modules(compiler,base/"tampered")
                (folder/"metadata").unlink()
                (folder/"metadata").symlink_to(folder/"manifest")
                with self.assertRaisesRegex(SystemExit,"pinned public layout module"):
                    p.copy_verified_layout_modules(compiler,base/"alias")

    def test_publisher_refuses_absent_actual_azd_compile_receipt(self):
        p=self.policy
        with self.assertRaisesRegex(SystemExit,"actual verified Azd parameter compilation"):
            with p.provision_layout_compiler("test","true",{"REVIEWED_LAYOUT_COMPILER":"/synthetic/bicep"}) as wrapper:
                self.assertTrue(Path(wrapper).is_file())
                self.assertFalse(Path(wrapper).is_symlink())
        self.assertFalse(Path(wrapper).exists())

    def test_actual_azd_compiler_checks_arguments_and_inputs_before_returning_parameters(self):
        import io
        p=self.policy
        target=Path("infra/main.bicepparam").resolve()
        with TemporaryDirectory() as home:
            outfile=Path(home)/"receipt"
            env={"AZURE_ENV_NAME":"test","CUSTOM_DOMAIN_NAME":"fixture.test",
                 "APPSETTING_PUBLIC":"fictional","APPSETTING_KV_PRIVATE":"synthetic-must-not-reach-bicep",
                 "AppSetting_kv_MixedCase":"must-never-enter-bicep",
                 "ACTIONS_ID_TOKEN_REQUEST_TOKEN":"fictional-oidc","AZURE_CLIENT_SECRET":"fictional-auth"}
            args=["build-params",str(target),"--stdout"]
            with patch.object(p,"require_compiled_item_layout",return_value=b"verified-json") as proof:
                for badargs,badenv in ((["build",str(target),"--stdout"],env),(["build-params","other","--stdout"],env),
                                       (args,env|{INPUT:"false"}),(args,env|{"AZURE_ENV_NAME":"prod"})):
                    out=io.BytesIO()
                    with self.assertRaises(SystemExit):
                        p.emit_azd_item_layout("test","true","/synthetic/compiler",str(target),str(outfile),badargs,badenv,out)
                    self.assertEqual(b"",out.getvalue())
                    self.assertFalse(outfile.exists())
                proof.assert_not_called()
                out=io.BytesIO()
                p.emit_azd_item_layout("test","true","/synthetic/compiler",str(target),str(outfile),args,env,out)
                proof.assert_called_once_with("test","true",{"REVIEWED_LAYOUT_COMPILER":"/synthetic/compiler"},
                                              actual_inputs={"CUSTOM_DOMAIN_NAME":"fixture.test","APPSETTING_PUBLIC":"fictional"})
                self.assertEqual(b"verified-json",out.getvalue())
                self.assertEqual(b"test:true",outfile.read_bytes())

    def test_optional_azd_validation_snapshot_never_overwrites_or_accepts_other_modes(self):
        p=self.policy
        with TemporaryDirectory() as directory:
            source=Path(directory)/"main.bicepparam"; source.write_text("fictional")
            path=source.with_suffix(".snapshot.json")
            for args in (["--location"], ["--config","bad"], ["--location","bad/param"],
                         ["--resource-group","rg-niobium-invoicing-prod"],
                         ["--location","westus2","--location","other"]):
                with self.assertRaisesRegex(SystemExit,"snapshot option"):
                    p.require_ordinary_azd_snapshot("test","true","missing",str(source),args,{})
                self.assertFalse(path.exists())
            for link in (False,True):
                if link: path.symlink_to(source)
                else: path.write_text("existing")
                with self.assertRaisesRegex(SystemExit,"fresh local Azd validation"):
                    p.require_ordinary_azd_snapshot("test","true","missing",str(source),[],{})
                self.assertEqual("fictional" if link else "existing",path.read_text())
                path.unlink()
            with self.assertRaisesRegex(SystemExit,"pinned ordinary layout compiler"):
                p.require_ordinary_azd_snapshot("test","true","missing",str(source),[],{})
            self.assertFalse(path.exists())

    def test_missing_or_unpinned_azd_binary_is_not_accepted(self):
        p=self.policy
        with TemporaryDirectory() as directory:
            with self.assertRaisesRegex(SystemExit,"installed reviewed Azure Developer CLI"):
                p.verified_layout_azd({"PATH":directory})
            binary=Path(directory)/"azd";binary.write_bytes(b"not azure developer cli");binary.chmod(0o500)
            with self.assertRaisesRegex(SystemExit,"pinned Azure Developer CLI"):
                p.verified_layout_azd({"REVIEWED_LAYOUT_AZD":str(binary)})
            alias=Path(directory)/"alias";alias.symlink_to(binary)
            with self.assertRaisesRegex(SystemExit,"installed reviewed Azure Developer CLI"):
                p.verified_layout_azd({"REVIEWED_LAYOUT_AZD":str(alias)})

    def test_workflow_primes_only_fixed_public_modules_before_any_azure_login(self):
        p=self.policy
        sections=re.split(r"(?m)^  ([a-z][a-z0-9-]*):[ ]*$",self.workflow)
        jobs=dict(zip(sections[1::2],sections[2::2]))
        names={"prepare","deploy-test","prod","manual-test","manual-prod"}
        self.assertEqual(names,{name for name,s in jobs.items() if "install_layout_compiler" in s})
        expected={relative.split("/")[0].replace("bicep$","").replace("$","/")+":"+relative.split("/")[1][:-1]
                  for relative in p.LAYOUT_PUBLIC_MODULES}
        for name in names:
            step=jobs[name]
            marker="      - &install_layout_compiler" if name=="prepare" else "      - *install_layout_compiler"
            self.assertEqual(1,step.count(marker))
            self.assertLess(step.index(marker),step.index("uses: azure/login@v3"))
            if name != "prepare":
                marker = "&install_reviewed_azd" if name=="deploy-test" else "*install_reviewed_azd"
                self.assertLess(step.index(marker), step.index("uses: azure/login@v3"))
                self.assertLess(step.index("uses: azure/login@v3"), step.index("login_reviewed_azd"))
                self.assertNotIn("setup-azd",step)
        deploy=jobs["deploy-test"]
        install_azd=deploy.split("      - &install_reviewed_azd",1)[1].split("\n      - ",1)[0]
        login_azd=deploy.split("        run: &login_reviewed_azd",1)[1].split("\n      - ",1)[0]
        self.assertIn("azure-dev-cli_1.41.0/azd-linux-amd64.tar.gz",install_azd)
        self.assertLess(install_azd.index("sha256sum --check"),install_azd.index("tar -xOzf"))
        self.assertLess(install_azd.index(p.LAYOUT_AZD_SHA256),install_azd.index("chmod 500"))
        self.assertLess(login_azd.index(p.LAYOUT_AZD_SHA256),login_azd.index('"$REVIEWED_LAYOUT_AZD" auth login'))
        self.assertNotIn("azd auth login",login_azd)
        install=jobs["prepare"].split("      - &install_layout_compiler",1)[1].split("\n      - ",1)[0]
        self.assertIn(p.LAYOUT_COMPILER_SHA256,install)
        self.assertEqual(expected,set(re.findall(r"br/public:([^']+)'",install)))
        self.assertIn('"restore", str(folder/"public-modules.bicep")',install)
        self.assertNotIn("azd provision",install)

    def test_compiler_accepts_only_fixed_predecessor_and_rejects_explicit_design(self):
        p=self.policy
        from copy import deepcopy
        sample=json.loads((ROOT/"scripts/fixtures/ordinary-layout-compiled.json").read_text())
        for stage, desired in (("test","true"),("prod","false")):
            params={"environmentName":{"value":stage}}
            p.require_compiled_layout_contract(stage,desired,params,sample)
            with self.assertRaisesRegex(SystemExit,"no cutover"):
                p.require_compiled_layout_contract(stage,"false" if desired=="true" else "true",params,sample)
            k="useBillerScopedItemsForNewInvoices"
            explicit=deepcopy(sample)
            explicit["parameters"][k]={"type":"bool"}
            explicit["variables"]["scopedItemPilotSettings"][0]["value"]="[if(parameters('useBillerScopedItemsForNewInvoices'), 'true', 'false')]"
            with self.assertRaisesRegex(SystemExit,"predecessor layout contract"):
                p.require_compiled_layout_contract(stage,desired,params|{k:{"value":desired=="true"}},explicit)
            for edit in (
                lambda x:x["variables"].update(scopedItemPilotSetting="different"),
                lambda x:x["resources"]["app"]["properties"]["parameters"]["appSettings"].update(value="wrong"),
                lambda x:x["resources"]["app"]["properties"]["template"]["resources"]["functionApp"]["properties"]["parameters"]["configs"].update(value=[])):
                wrong=deepcopy(sample);edit(wrong)
                with self.assertRaises(SystemExit):p.require_compiled_layout_contract(stage,desired,params,wrong)

    def test_all_unresolved_setting_contributors_refuse_competing_layout_keys(self):
        from copy import deepcopy
        p=self.policy
        fixture=json.loads((ROOT/"scripts/fixtures/ordinary-layout-compiled.json").read_text())
        params={"environmentName":{"value":"test"}}
        p.require_compiled_layout_contract("test","true",params,fixture)
        names={"notificationFailureSettings", "testRecipientLinkSettings",
               "publicBillingEndpointSettings", "invoiceMcpOAuthSettings", "profileSettings"}
        self.assertEqual(names,set(p.LAYOUT_CONTRIBUTOR_SHA256))
        aliases=(SETTING, "bILLINGOPTIONS:usebillerscopeditemsfornewinvoices",
                 "KV_BillingOptions__UseBillerScopedItemsForNewInvoices",
                 "kv_billingoptions:USEBILLERSCOPEDITEMSFORNEWINVOICES")
        for name in names:
            for alias in aliases:
                for value in ("true","false"):
                    with self.subTest(contributor=name,alias=alias,value=value):
                        bad=deepcopy(fixture)
                        definition=bad["variables"][name]
                        if isinstance(definition,list):
                            definition.append({"name":alias,"value":value})
                        else:
                            # Preserve the original contribution and append the conflicting key.
                            self.assertIsInstance(definition,str)
                            self.assertTrue(definition.startswith("[") and definition.endswith("]"))
                            bad["variables"][name]=(
                                "[concat("+definition[1:-1]+", createArray(createObject('name', '"
                                +alias+"', 'value', '"+value+"')))]")
                        with self.assertRaisesRegex(SystemExit,"reviewed compiled Function App settings contributors"):
                            p.require_compiled_layout_contract("test","true",params,bad)
            missing=deepcopy(fixture)
            del missing["variables"][name]
            with self.assertRaisesRegex(SystemExit,"reviewed compiled Function App settings contributors"):
                p.require_compiled_layout_contract("test","true",params,missing)
        # The pinned local projection does not freeze unrelated ARM resources/variables.
        unrelated=deepcopy(fixture)
        unrelated["variables"]["fictionalResourceName"]="other"
        p.require_compiled_layout_contract("test","true",params,unrelated)

    def test_clean_package_verifier_requires_flag_absent_from_build_children(self):
        self.assertIn(INPUT,self.package.FORBIDDEN)

    def test_workflow_uses_fixed_tier_no_owner_layout_declaration(self):
        self.assertNotIn("vars."+INPUT,self.workflow)
        self.assertNotIn(INPUT+":",self.workflow)
        self.assertIn("predecessor-identity: ${{ steps.registration.outputs.predecessor-identity }}",self.workflow)
        self.assertIn("REVIEWED_PREDECESSOR_IDENTITY: ${{ needs.prepare.outputs.predecessor-identity }}",self.workflow)
        self.assertIn("REVIEWED_ITEM_LAYOUT_VALUE: ${{ needs.prepare.outputs.item-layout }}",self.workflow)
        guard=self.workflow.split("Recheck the exact prepared item layout",1)[1].split("\n  deploy-test:",1)[0]
        self.assertIn("REVIEWED_PREDECESSOR_IDENTITY: ${{ steps.registration.outputs.predecessor-identity }}",guard)
        self.assertIn("verify-item-layout",guard)
        self.assertNotIn("az deployment group create",guard)
        self.assertNotIn("infra/test-login-reader.bicep",self.workflow)

if __name__ == "__main__":
    unittest.main()
