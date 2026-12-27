"""Pure mocked contract for the proposed explicit ordinary item writer mode.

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
    # a selected predecessor is missing the explicit-layout contract; they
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

    def test_request_is_explicit_and_independent_of_tier(self):
        for stage in ("test","prod"):
            for raw in ("true","false"):
                with self.subTest(stage=stage, value=raw):
                    self.assertEqual(raw, self.policy.requested_item_layout({"AZURE_ENV_NAME":stage,INPUT:raw}))
        for invalid in (None,"","TRUE","False"," true","false\n",True,0,[]):
            with self.subTest(value=invalid), self.assertRaises(SystemExit):
                self.policy.requested_item_layout({INPUT:invalid})
        with patch.object(self.policy,"read_existing_item_layout") as read:
            with self.assertRaises(SystemExit):
                self.policy.require_current_item_layout({})
            read.assert_not_called()

    def test_readback_uses_one_value_projection_and_exact_boolean(self):
        for stage in ("test","prod"):
            for value in ("true","false"):
                env={INPUT:value,"AZURE_ENV_NAME":stage,"AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-"+stage,
                     "CUSTOM_DOMAIN_NAME":self.policy.HOSTS[stage]}
                # Exercise actual pinned target and command construction with
                # entirely fictional projected output; no Azure operation.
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
        for raw, actual in (("true","false"),("false","true")):
            with patch.object(self.policy,"read_existing_item_layout",return_value=actual) as read:
                with self.assertRaisesRegex(SystemExit,"no cutover"):
                    self.policy.require_current_item_layout({INPUT:raw})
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
                p.prepare({INPUT:"true"})
            digest.assert_not_called()
            signing.assert_not_called()
            oauth.assert_not_called()

    def test_actual_prod_publisher_refuses_opposite_layout_before_signing_and_package(self):
        p=self.policy
        env={INPUT:"true","AZURE_ENV_NAME":"prod","AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-prod",
             "CUSTOM_DOMAIN_NAME":p.HOSTS["prod"],"SourceRevisionId":"a"*40}
        with (patch.object(p,"reviewed_version",return_value=2),
              patch.object(p,"verified_layout_azd",return_value="azd"),
              patch.object(p,"user_settings",return_value={}),
              patch.object(p,"access",return_value="read"),
              patch.object(p,"read_existing_item_layout",return_value="false") as read,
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

    def test_legacy_rollback_readback_does_not_require_new_publish_input(self):
        for raw, label in (("true","biller-scoped-write"),("false","legacy-write")):
            with patch.object(self.policy,"read_existing_item_layout",return_value=raw) as read:
                self.policy.verify_release_item_layout({},SimpleNamespace(itemLayout=label))
                read.assert_called_once_with({})
        with patch.object(self.policy,"read_existing_item_layout",return_value="false"):
            with self.assertRaises(SystemExit):
                self.policy.verify_release_item_layout({},SimpleNamespace(itemLayout="biller-scoped-write"))

    def test_compiler_binding_is_exact_exclusive_and_removed_after_failure(self):
        p = self.policy
        self.assertEqual(Path("infra/.reviewed-item-layout"), p.ITEM_LAYOUT_BINDING)
        with TemporaryDirectory() as directory:
            target = Path(directory) / "binding"
            with patch.object(p, "ITEM_LAYOUT_BINDING", target):
                for stage in ("test", "prod"):
                    for value in ("true", "false"):
                        with self.assertRaisesRegex(RuntimeError, "synthetic"):
                            with p.bind_item_layout(stage, value):
                                self.assertEqual(f"{stage}:{value}", target.read_text())
                                raise RuntimeError("synthetic")
                        self.assertFalse(target.exists())
                for stage, value in (("dev", "true"), ("prod", "TRUE"), ("test", None)):
                    with self.assertRaises(SystemExit), p.bind_item_layout(stage, value):
                        self.fail("Invalid input reached provision")
                self.assertFalse(target.exists())
                target.write_text("stale")
                with self.assertRaises(SystemExit), p.bind_item_layout("test", "false"):
                    self.fail("Stale binding reached provision")
                self.assertEqual("stale", target.read_text())
                alias = Path(directory) / "alias"
                alias.symlink_to(target)
                with patch.object(p, "ITEM_LAYOUT_BINDING", alias):
                    with self.assertRaises(SystemExit), p.bind_item_layout("test", "false"):
                        self.fail("Symlink reached provision")
                self.assertTrue(alias.is_symlink())
                self.assertEqual("stale", target.read_text())

    def test_invalid_binding_stops_preparation_and_prod_before_signing(self):
        for stage, p in (("test", self.prepare_policy), ("prod", self.policy)):
            env = {INPUT: "true", "AZURE_ENV_NAME": stage, "AZURE_RESOURCE_GROUP": "rg-niobium-invoicing-" + stage,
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
                stack.enter_context(patch.object(p, "read_existing_item_layout", return_value="true"))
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

    def test_binding_created_during_build_stops_before_legacy_fence(self):
        for kind in ("file", "symlink"):
            refusal, commands, reads, *rest = self._test_publish(["true"], observed=(1, "a"*40), collision=kind)
            self.assertIn("fresh invoice item binding", refusal)
            self.assertEqual([["azd", "package"]], commands)
            self.assertEqual(1, reads)
            self.assertEqual([0, 0, 0, 0, 0], rest)

    def _test_publish(self, readbacks, *, prepared="true", layout="biller-scoped-write", observed=(2,"a"*40),
                      collision=None, compiler=None):
        p=self.policy
        env={INPUT:"true",
            "REVIEWED_ITEM_LAYOUT_VALUE":prepared,
            "REVIEWED_OAUTH_ACCESS":"read",
            "REVIEWED_OAUTH_WORKFLOW_PERMISSIONS":"",
            "REVIEWED_OAUTH_TEST_SIGNED_CHATGPT":"false",
            "SourceRevisionId":"a"*40, "REVIEWED_RELEASE_PUBLISHER_SHA":"b"*40,
            "RUNNER_TEMP":"/fictional"}
        manifest=Mock(itemLayout=layout,source="a"*40,run=1,attempt=1,publisher="b"*40)
        with ExitStack() as stack:
            def m(name,**kwargs):
                return stack.enter_context(patch.object(p,name,**kwargs))
            binding = Path(stack.enter_context(TemporaryDirectory())) / "binding"
            stack.enter_context(patch.object(p, "ITEM_LAYOUT_BINDING", binding))
            m("deployment_target",return_value=("test","fixture"))
            m("reviewed_version",return_value=2)
            m("user_settings",return_value={})
            m("access",return_value="read")
            m("workflow_permissions",return_value="")
            m("signed_client_enabled",return_value="false")
            m("oauth_settings",return_value={})
            m("clean_build_environment",return_value=nullcontext({}))
            m("deployed_identity",return_value=observed)
            m("fence_settings",return_value={})
            m("verified_layout_azd",return_value="azd")
            m("provision_layout_compiler",return_value=nullcontext("/synthetic/bound-bicep"))
            m("require_compiled_item_layout",side_effect=compiler)
            m("create_manifest",return_value=manifest)
            m("observed_package_identity",return_value=("a"*40,"1","1","b"*40))
            read=m("read_existing_item_layout",side_effect=readbacks)
            fence=m("establish_fence")
            guard=m("guard_billee_cutover")
            reconcile=m("reconcile_authorization")
            custody=m("AzureCustody")
            receipt=m("write_receipt")
            stack.enter_context(patch.object(p.tempfile,"TemporaryDirectory",return_value=nullcontext("/fictional")))
            def observe(args, **kwargs):
                self.assertEqual("test", args[args.index("--environment")+1])
                if args[1] == "provision":
                    self.assertEqual("/synthetic/bound-bicep",kwargs["env"]["AZD_BICEP_TOOL_PATH"])
                    self.assertEqual("test:true", binding.read_text())
                    self.assertEqual("true", kwargs["env"][INPUT])
                else:
                    self.assertFalse(binding.exists())
                    if collision == "file":
                        binding.write_text("stale")
                    elif collision == "symlink":
                        binding.symlink_to(binding.parent / "absent")
            command=stack.enter_context(patch.object(p.subprocess,"run",side_effect=observe))
            refused=None
            try:
                p.publish(env)
            except SystemExit as ex:
                refused=str(ex)
            if collision == "file":
                self.assertEqual("stale", binding.read_text())
            elif collision == "symlink":
                self.assertTrue(binding.is_symlink())
            else:
                self.assertFalse(binding.exists())
            return (refused,[call.args[0][:2] for call in command.call_args_list],read.call_count,
                    fence.call_count,guard.call_count,reconcile.call_count,custody.call_count,receipt.call_count)

    def test_compilation_refusal_prevents_legacy_fence_and_any_write(self):
        for blocked, expected in ((1, []), (2, [["azd","package"]])):
            seen = []
            def compiler(stage, value, env):
                seen.append((stage, value))
                if len(seen) == blocked:
                    raise SystemExit("Unverified compiled ordinary invoice placement.")
            refusal,commands,reads,*rest = self._test_publish(["true"], observed=(1,"a"*40), compiler=compiler)
            self.assertIn("Unverified compiled", refusal)
            self.assertEqual(expected, commands)
            self.assertEqual([("test","true")]*blocked, seen)
            self.assertEqual([0,0,0,0,0], rest)

    def test_prepare_checks_compilation_before_any_signing_write(self):
        p=self.policy
        for stage, value in (("test","false"),("prod","true")):
            env = {"AZURE_ENV_NAME":stage, INPUT:value}
            with (TemporaryDirectory() as directory,
                  patch.object(p, "ITEM_LAYOUT_BINDING", Path(directory)/"binding"),
                  patch.object(p,"reviewed_version",return_value=2),
                  patch.object(p,"user_settings",return_value={}),
                  patch.object(p,"require_current_item_layout",return_value=value),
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
            env={"AZURE_ENV_NAME":"test",INPUT:"true","CUSTOM_DOMAIN_NAME":"fixture.test",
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

    def test_real_compiler_projection_policy_accepts_only_proved_layout_paths_and_types(self):
        p=self.policy
        from copy import deepcopy
        sample=json.loads((ROOT/"scripts/fixtures/ordinary-layout-compiled.json").read_text())
        for stage in ("test","prod"):
            for desired in ("false","true"):
                legacy=deepcopy(sample)
                params={"environmentName":{"value":stage}}
                if (stage=="test") == (desired=="true"):
                    p.require_compiled_layout_contract(stage,desired,params,legacy)
                else:
                    with self.assertRaisesRegex(SystemExit,"no cutover"):
                        p.require_compiled_layout_contract(stage,desired,params,legacy)
                k="useBillerScopedItemsForNewInvoices"
                explicit=deepcopy(sample)
                explicit["parameters"][k]={"type":"bool"}
                explicit["variables"]["scopedItemPilotSettings"][0]["value"] = "[if(parameters('useBillerScopedItemsForNewInvoices'), 'true', 'false')]"
                tested=params|{k:{"value":desired=="true"}}
                p.require_compiled_layout_contract(stage,desired,tested,explicit)
                for bad in (params,params|{k:{"value":desired}},params|{k:{"value":desired!="true"}},
                            tested|{"environmentName":{"value":"different"}}):
                    with self.assertRaises(SystemExit):
                        p.require_compiled_layout_contract(stage,desired,bad,explicit)
                for edit in (
                    lambda x:x["variables"].update(scopedItemPilotSetting="different"),
                    lambda x:x["resources"]["app"]["properties"]["parameters"]["appSettings"].update(value="wrong"),
                    lambda x:x["resources"]["app"]["properties"]["template"]["resources"]["functionApp"]["properties"]["parameters"]["configs"].update(value=[]),
                    lambda x:x["parameters"][k].update(defaultValue=True)):
                    wrong=deepcopy(explicit); edit(wrong)
                    with self.assertRaises(SystemExit):
                        p.require_compiled_layout_contract(stage,desired,tested,wrong)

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

    def test_publish_rejects_preparation_drift_before_any_read_or_package(self):
        self.assertEqual(("Missing or invalid same prepared TEST invoice item writer mode.",[],0,0,0,0,0,0),
            self._test_publish([],prepared="false"))

    def test_publish_initial_existing_drift_before_package(self):
        self.assertEqual(("Missing or invalid current invoice item writer mode (no cutover).",[],1,0,0,0,0,0),
            self._test_publish(["false"]))

    def test_publish_stops_before_provision_on_changed_current_or_custody_selection(self):
        refusal,commands,reads,*rest=self._test_publish(["true","false"])
        self.assertIn("no cutover",refusal)
        self.assertEqual([["azd","package"]],commands)
        self.assertEqual(2,reads)
        self.assertEqual([0,0,0,0,0],rest)
        refusal,commands,reads,*rest=self._test_publish(["true"],layout="legacy-write")
        self.assertIn("custody invoice item writer mode",refusal)
        self.assertEqual([["azd","package"]],commands)
        self.assertEqual(1,reads)
        self.assertEqual([0,0,0,0,0],rest)

    def test_publish_stops_before_existing_wire_fence_on_layout_drift(self):
        refusal,commands,reads,*rest=self._test_publish(["true","false"],observed=(1,"a"*40))
        self.assertIn("no cutover",refusal)
        self.assertEqual([["azd","package"]],commands)
        self.assertEqual(2,reads)
        self.assertEqual([0,0,0,0,0],rest)

    def test_publish_stops_before_reconciliation_custody_or_deploy_on_postprovision_drift(self):
        refusal,commands,reads,*rest=self._test_publish(["true","true","false"])
        self.assertIn("reviewed invoice item writer mode",refusal)
        self.assertEqual([["azd","package"],["azd","provision"]],commands)
        self.assertEqual(3,reads)
        self.assertEqual([0,0,0,0,0],rest)

    def test_publish_stops_after_retained_custody_before_deploy_on_drift(self):
        refusal,commands,reads,*rest=self._test_publish(["true"]*4+["false"])
        self.assertIn("reviewed invoice item writer mode",refusal)
        self.assertEqual([["azd","package"],["azd","provision"]],commands)
        self.assertEqual(5,reads)
        # Custody and its retained receipt are not an accepted release.
        self.assertEqual([0,0,1,1,1],rest)

    def test_publish_postdeploy_or_final_health_drift_never_declares_success(self):
        for count in (5,7):
            refusal,commands,reads,*rest=self._test_publish(["true"]*count+["false"])
            self.assertIn("reviewed invoice item writer mode",refusal)
            self.assertEqual([["azd","package"],["azd","provision"],["azd","deploy"]],commands)
            self.assertEqual(count+1,reads)
            self.assertEqual([0,0,1,1,1],rest)

    def test_wire_reopening_checks_after_wait_immediately_before_and_after_setting(self):
        p=self.policy
        env={INPUT:"true"}
        manifest=SimpleNamespace(itemLayout="biller-scoped-write")
        for readbacks,sets,waits in ((["false"],0,1),(["true","false"],1,1),
                                    (["true","true","false"],1,2)):
            with (patch.object(p,"deployment_target",return_value=("test","fixture")),
                  patch.object(p,"await_evidence") as wait,
                  patch.object(p,"read_existing_item_layout",side_effect=readbacks),
                  patch.object(p,"app_settings_command") as command,
                  patch("builtins.print") as success):
                with self.assertRaisesRegex(SystemExit,"reviewed invoice item writer mode"):
                    p.restore_fence(env,{},"a"*40,manifest)
                self.assertEqual(sets,command.call_count)
                self.assertEqual(waits,wait.call_count)
                success.assert_not_called()
                if sets:
                    command.assert_called_once_with(env,"set","--settings",p.FENCE+"=false",
                                                    p.OAUTH_ENABLED+"=false","--output","none")

    def test_publish_matching_observations_preserve_existing_ordinary_order(self):
        refusal,commands,reads,*rest=self._test_publish(["true"]*8)
        self.assertIsNone(refusal)
        self.assertEqual([["azd","package"],["azd","provision"],["azd","deploy"]],commands)
        self.assertEqual(8,reads)
        self.assertEqual([0,0,1,1,1],rest)

    def test_manifest_explicit_writer_independent_of_tier(self):
        c=self.custody
        env={"SourceRevisionId":"a"*40,"REVIEWED_RELEASE_PUBLISHER_SHA":"b"*40,
             "GITHUB_RUN_ID":"1","GITHUB_RUN_ATTEMPT":"1","APPSETTING_SERVICE_VERSION":"1.0.0"}
        with (patch.object(c,"inspect_package",return_value=("c"*64,128)) as inspect,
              patch.object(c,"read_application_contract",return_value="d"*64),
              patch.object(c,"verify_worker_identity"),
              patch.object(c,"sha_file",return_value="c"*64)):
            for stage in ("test","prod"):
                for raw,label in (("true","biller-scoped-write"),("false","legacy-write")):
                    manifest=c.create_manifest(Path("/fictional.zip"),env|{"AZURE_ENV_NAME":stage,INPUT:raw},2)
                    self.assertEqual(label,manifest.itemLayout)
                    self.assertEqual(stage,manifest.environment)
            self.assertEqual(4,inspect.call_count)
            for invalid in (None,True,"TRUE",""," false"):
                with self.assertRaises(c.CustodyError):
                    c.create_manifest(Path("/fictional.zip"),env|{"AZURE_ENV_NAME":"test",INPUT:invalid},2)
            self.assertEqual(4,inspect.call_count)

    def test_clean_package_verifier_requires_flag_absent_from_build_children(self):
        self.assertIn(INPUT,self.package.FORBIDDEN)

    def test_workflow_binds_explicit_mode_to_all_five_normal_publisher_jobs(self):
        # The exact workflow uses the established two-space jobs, six-space
        # steps and existing GitHub anchor conventions. Keep normal pure
        # Python discovery dependency-free; YAML parsing is an additional
        # reviewed source proof, not an implicit package install.
        sections=re.split(r"(?m)^  ([a-z][a-z0-9-]*):[ ]*$",self.workflow)
        jobs=dict(zip(sections[1::2],sections[2::2]))
        names={"prepare","deploy-test","prod","manual-test","manual-prod"}
        found={name for name,job in jobs.items() if "id: item-layout" in job or
               "- *validate_ordinary_item_layout" in job}
        self.assertEqual(names,found)
        raw_line="          "+INPUT+": "+RAW
        expected_bindings={"prepare":1,"deploy-test":1,"prod":1,"manual-test":2,"manual-prod":1}
        for name in names:
            job=jobs[name]
            marker=("id: item-layout" if name in ("prepare","deploy-test")
                    else "- *validate_ordinary_item_layout")
            self.assertEqual(1,job.count(marker))
            self.assertEqual(1,job.count("azure/login@"))
            self.assertLess(job.index(marker),job.index("azure/login@"))
            self.assertEqual(expected_bindings[name],job.count(raw_line))
        prepare=jobs["prepare"]
        self.assertIn("      - &validate_ordinary_item_layout",prepare)
        self.assertIn("DECLARED_ITEM_LAYOUT: "+DECLARED,prepare)
        self.assertIn('value not in ("true", "false")',prepare)
        self.assertIn("expected is not None and expected != value",prepare)
        self.assertIn("item-layout: ${{ steps.registration.outputs.item-layout }}",prepare)
        auto=jobs["deploy-test"]
        self.assertIn("DECLARED_ITEM_LAYOUT: "+DECLARED,auto)
        self.assertIn("EXPECTED_PREPARED_ITEM_LAYOUT: ${{ needs.prepare.outputs.item-layout }}",auto)
        self.assertIn("run: *validate_item_layout_value",auto)
        self.assertIn("REVIEWED_ITEM_LAYOUT_VALUE: ${{ needs.prepare.outputs.item-layout }}",auto)
        self.assertIn("REVIEWED_ITEM_LAYOUT_VALUE: ${{ steps.registration.outputs.item-layout }}",
                      jobs["manual-test"])
        grant=prepare.split("Grant the shared OIDC identity read access to the TEST Login table",1)[1]
        self.assertIn(INPUT+": ${{ steps.registration.outputs.item-layout }}",grant)
        self.assertLess(grant.index("verify-item-layout"),grant.index("az deployment group create"))


if __name__ == "__main__":
    unittest.main()
