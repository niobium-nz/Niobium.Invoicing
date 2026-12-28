import importlib.util
import errno
import http.client
import io
import json
import re
import socket
import ssl
import subprocess
import sys
from dataclasses import replace
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import MagicMock, Mock, patch
from urllib import error
from zipfile import ZipFile
import unittest

import release_custody as custody
from test_release_custody import env, make_archive, immutable_metadata

# The protected helper is exercised while inert during preparation, then
# the exact activated bytes are exercised under the normal active path.
staged_custody=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/protected/scripts/release_custody.py"
if staged_custody.is_file():
    source=importlib.util.spec_from_file_location("staged_release_custody",staged_custody)
    custody=importlib.util.module_from_spec(source)
    sys.modules[source.name]=custody
    source.loader.exec_module(custody)

spec=importlib.util.spec_from_file_location("rollback_release",Path(__file__).with_name("rollback-release.py"))
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
module.custody=custody
# Stage one tests load the exact inactive reviewed replacement, while the
# actual active predecessor remains untouched until controlled activation.
staged=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/deployment_identity.py"
if staged.is_file():
    source=importlib.util.spec_from_file_location("staged_delivery",staged)
    module.delivery=importlib.util.module_from_spec(source)
    source.loader.exec_module(module.delivery)


def receipt(root,manifest,name):
    path=Path(root)/name
    with ZipFile(path,"w") as archive:
        archive.writestr("release-package-receipt.json",json.dumps(custody.sanitized_receipt(manifest)))
    selected={"tier":manifest.environment,"source":manifest.source,"publisher":manifest.publisher,
              "run":manifest.run,"attempt":manifest.attempt,"artifact":999,"digest":custody.sha_file(path)}
    return path,selected


def fixture(root,action="check",other=None):
    package=Path(root)/"package.zip"
    make_archive(package)
    current=custody.create_manifest(package,env(),2)
    target=replace(current,source="c"*40,run=124)
    if other:
        target=other(target)
    current_path,current_receipt=receipt(root,current,"current.zip")
    target_path,target_receipt=receipt(root,target,"target.zip")
    selection={"tier":"test","action":action,"current":current_receipt,"target":target_receipt}
    settings=env() | {"ROLLBACK_SELECTION":json.dumps(selection),"RUNNER_TEMP":str(root),
                      "GITHUB_ACTIONS":"true","GITHUB_REF":"refs/heads/main"}
    report=Path(root)/"report.json"
    return current,target,current_path,target_path,settings,report


class RollbackContractTests(unittest.TestCase):
    def setUp(self):
        provision=patch.object(custody,"read_worker_metadata",return_value=immutable_metadata(custody,"a"*40,"b"*40,"123","2"))
        provision.start(); self.addCleanup(provision.stop)

    def test_restored_manifest_refuses_any_operational_rollback_even_same_contract(self):
        if not hasattr(custody,"RESTORED_STORAGE_CONTRACT"):
            self.fail("The restored custody verifier must be tested against its staged successor.")
        with TemporaryDirectory() as root:
            current,target,*_=fixture(root)
            current=replace(current,storageContract=2,itemLayout="legacy-write")
            target=replace(target,storageContract=2,itemLayout="legacy-write")
            class OldDelivery:
                verify_release_item_layout=Mock()
            with patch.object(module,"delivery",OldDelivery()),patch.object(module,"require_observed_release"), \
                 patch.object(custody,"application_compatible",return_value=True),patch.object(custody,"compatible",return_value=True):
                with self.assertRaisesRegex(custody.CustodyError,"historical predecessor only"):
                    module.compatible_configuration({},current,target)

    def test_receipt_is_bound_to_exact_GitHub_archive_and_selected_release(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            chosen=module.selection(settings)
            self.assertEqual(custody.sanitized_receipt(target),module.read_receipt(q,chosen["target"]))
            with self.assertRaises(custody.CustodyError):
                module.read_receipt(q,chosen["target"] | {"digest":"1"*64})
            with self.assertRaises(custody.CustodyError):
                module.read_receipt(q,chosen["target"] | {"publisher":"e"*40})
            with self.assertRaises(custody.CustodyError):
                module.selection(settings | {"GITHUB_REF":"refs/heads/feature"})

    def test_private_manifest_must_match_every_digest_receipt_coordinate(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            private=Mock()
            private.load_manifest.return_value=target
            data=module.read_receipt(q,module.selection(settings)["target"])
            self.assertEqual(target,module.manifest_from(private,data))
            private.load_manifest.return_value=replace(target,source="d"*40)
            with self.assertRaises(custody.CustodyError):
                module.manifest_from(private,data)

    def test_check_verifies_both_compatible_packages_and_does_not_deploy(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",return_value={"same":"setting"}), \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(0,module.main(settings,p,q,report,False))
                deploy.assert_not_called()
                self.assertEqual(2,private.restore_bytes.call_count)
            evidence=json.loads(report.read_text())
            self.assertEqual("compatible_verified_check",evidence["status"])
            self.assertTrue(evidence["packageBytesVerified"])
            self.assertEqual(target.sha256,evidence["packageSha256"])

    def test_incompatible_release_refuses_before_package_or_deployment(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback",lambda x:replace(x,wire=1))
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(1,module.main(settings,p,q,report,False))
                private.restore_bytes.assert_not_called()
                deploy.assert_not_called()
            self.assertIn("incompatible",json.loads(report.read_text())["reason"])

    def test_legacy_or_changed_application_contract_refuses_before_download_or_deployment(self):
        for change in (lambda x:replace(x,schema=1,applicationContractSchema=None,applicationContractSha256=None),
                       lambda x:replace(x,applicationContractSha256="f"*64)):
            for action in ("check","rollback"):
                with self.subTest(action=action), TemporaryDirectory() as root:
                    current,target,p,q,settings,report=fixture(root,action,change)
                    private=Mock()
                    private.load_manifest.side_effect=[current,target]
                    with patch.object(module.custody,"AzureCustody",return_value=private), \
                         patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                        self.assertEqual(1,module.main(settings,p,q,report,False))
                        private.restore_bytes.assert_not_called()
                        deploy.assert_not_called()
                    self.assertIn("application/queue release contract",json.loads(report.read_text())["reason"])

    def test_restore_uses_exact_private_package_and_same_configuration_readback(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback")
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",return_value={"same":"value"}) as configuration, \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(0,module.main(settings,p,q,report,False))
                deploy.assert_called_once()
                self.assertEqual(target,deploy.call_args.args[3])
                self.assertEqual(current,deploy.call_args.args[4])
                self.assertEqual((settings|{"CUSTOM_DOMAIN_NAME":module.delivery.HOSTS["test"]},target,target),configuration.call_args.args)
            evidence=json.loads(report.read_text())
            self.assertEqual("package_deployed",evidence["status"])
            self.assertTrue(evidence["verifiedHealth"])
            self.assertEqual("required",evidence["acceptance"])

    def test_same_running_package_rechecks_without_deploying(self):
        with TemporaryDirectory() as root:
            current,_,p,_,settings,report=fixture(root,"rollback")
            selected=json.loads(settings["ROLLBACK_SELECTION"])
            selected["target"]=selected["current"].copy()
            settings=settings | {"ROLLBACK_SELECTION":json.dumps(selected)}
            private=Mock()
            private.load_manifest.side_effect=[current,current]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",return_value={"same":"value"}) as configuration, \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(0,module.main(settings,p,p,report,False))
                deploy.assert_not_called()
                private.restore_bytes.assert_called_once()
                self.assertEqual(current,private.restore_bytes.call_args.args[0])
                self.assertEqual(3,configuration.call_count)
                for observed in configuration.call_args_list:
                    self.assertEqual((settings|{"CUSTOM_DOMAIN_NAME":module.delivery.HOSTS["test"]},current,current),observed.args)
            evidence=json.loads(report.read_text())
            self.assertEqual("already_running",evidence["status"])
            self.assertEqual("complete",evidence["phase"])
            self.assertTrue(evidence["packageBytesVerified"])
            self.assertTrue(evidence["verifiedHealth"])
            self.assertEqual(current.source,evidence["current"])
            self.assertEqual(current.source,evidence["target"])
            self.assertEqual(current.run,evidence["currentRun"])
            self.assertEqual(current.run,evidence["targetRun"])
            self.assertEqual("required",evidence["acceptance"])

    def test_changed_configuration_during_custody_download_never_deploys(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback")
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",side_effect=[{"same":"old"},{"same":"new"}]), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(1,module.main(settings,p,q,report,False))
                deploy.assert_not_called()
            self.assertIn("during custody",json.loads(report.read_text())["reason"])

    def test_actual_static_and_signed_metadata_compatibility_and_invalid_registry(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            delivery=module.delivery
            def exercise(signed=False, stage="test", change=None, metadata_change=None, resource_change=None, valid=True, enabled=True):
                selected=replace(current,environment=stage,itemLayout="biller-scoped-write" if stage=="test" else "legacy-write")
                other=replace(target,environment=stage,itemLayout=selected.itemLayout)
                origin="https://"+delivery.HOSTS[stage]
                prefix="INVOICEMCPOAUTHOPTIONS__"
                values={delivery.FENCE:"false",delivery.OAUTH_ENABLED:str(enabled).lower(),prefix+"CLEANUPENABLED":"true",
                        "AzureWebJobs.InvoiceMcpOAuthCleanup.Disabled":"false",
                        "AzureWebJobs_InvoiceMcpOAuthCleanup_Disabled":"false",
                        "BillingOptions__UseBillerScopedItemsForNewInvoices":"true" if stage=="test" else "false"}
                if enabled:
                    values.update({prefix+"ISSUER":origin,prefix+"RESOURCE":origin+"/mcp",prefix+"MAXIMUMSTARTSPERMINUTE":"16",
                       prefix+"SIGNINGKEY":f"@Microsoft.KeyVault(SecretUri=https://niobiuminvoicing-kv-{stage}.vault.azure.net/secrets/{delivery.KEY_NAME}/"+"1"*32+")",
                       prefix+"CLIENTS__0__CLIENTID":"synthetic-public-registration-id",prefix+"CLIENTS__0__TYPE":"Confidential",
                       prefix+"CLIENTS__0__REDIRECTURIS__0":"https://callback.example.invalid/oauth",prefix+"CLIENTS__0__CLIENTSECRETSHA256":"2"*64,
                       prefix+"CLIENTS__0__ALLOWEDSCOPES":"invoicing.mcp.read invoicing.mcp.billees"})
                methods=["client_secret_basic","client_secret_post"]
                scopes=["invoicing.mcp.read","invoicing.mcp.billees"]
                metadata={"issuer":origin,"authorization_endpoint":origin+"/oauth/authorize","token_endpoint":origin+"/oauth/token",
                          "revocation_endpoint":origin+"/oauth/revoke","response_types_supported":["code"],
                          "grant_types_supported":["authorization_code","refresh_token"],"code_challenge_methods_supported":["S256"],
                          "token_endpoint_auth_methods_supported":list(methods),"revocation_endpoint_auth_methods_supported":list(methods),
                          "scopes_supported":scopes,"authorization_response_iss_parameter_supported":True}
                if signed:
                    values.update({prefix+"CLIENTS__1__CLIENTID":delivery.SIGNED_CLIENT,prefix+"CLIENTS__1__TYPE":"ChatGptClientMetadataDocument",
                        prefix+"CLIENTS__1__REDIRECTURIS__0":delivery.SIGNED_CALLBACK,prefix+"CLIENTS__1__ALLOWEDSCOPES":delivery.READ})
                    metadata.update(client_id_metadata_document_supported=True,token_endpoint_auth_signing_alg_values_supported=["RS256"],
                                    revocation_endpoint_auth_signing_alg_values_supported=["RS256"])
                    metadata["token_endpoint_auth_methods_supported"].append("private_key_jwt")
                    metadata["revocation_endpoint_auth_methods_supported"].append("private_key_jwt")
                resource={"resource":origin+"/mcp","authorization_servers":[origin],"scopes_supported":scopes,"bearer_methods_supported":["header"]}
                if change: change(values)
                if metadata_change: metadata_change(metadata)
                if resource_change: resource_change(resource)
                health={"status":"ready","commit":selected.source,"releaseRun":str(selected.run),"releaseAttempt":str(selected.attempt),
                        "releasePublisher":selected.publisher,"billeeWireVersion":2,"privatePersistenceVersion":1,"mcpOAuthChallengeVersion":1}
                def public(tier,path):
                    self.assertEqual(stage,tier)
                    if path=="/health":return 200,health
                    return (200,metadata if path=="/.well-known/oauth-authorization-server" else resource) if enabled else (404,{})
                def appsettings(env,op,*args):
                    self.assertEqual("list",op)
                    self.assertEqual(delivery.HOSTS[stage],env["CUSTOM_DOMAIN_NAME"])
                    if "[].name" in args:return json.dumps(list(values))
                    projection=args[args.index("--query")+1]
                    flag="BillingOptions__UseBillerScopedItemsForNewInvoices"
                    if projection==f"[].{{name:name,value:(name=='{flag}' && value)}}":
                        return json.dumps([dict(name=k,value=v if k==flag else False) for k,v in values.items()])
                    # The stage preparation still uses the exact active predecessor.
                    if projection.startswith("[?name=="):
                        return json.dumps([dict(name=flag,value=values[flag])])
                    return json.dumps([dict(name=k,value=v) for k,v in values.items()])
                configured=settings|{"AZURE_ENV_NAME":stage,"AZURE_RESOURCE_GROUP":f"rg-niobium-invoicing-{stage}","CUSTOM_DOMAIN_NAME":delivery.HOSTS[stage]}
                with patch.object(delivery,"public_response",side_effect=public), \
                     patch.object(delivery,"strict_public_response",side_effect=lambda tier,path,**kwargs:
                         delivery.PublicObservation(delivery.PublicResponseKind.HTTP,*public(tier,path))), \
                     patch.object(delivery,"app_settings_command",side_effect=appsettings):
                    if valid:
                        snapshot=module.compatible_configuration(configured,selected,other)
                        self.assertEqual(signed,snapshot["__signed_client__"])
                        return snapshot
                    else:
                        with self.assertRaises(custody.CustodyError): module.compatible_configuration(configured,selected,other)
            cleanup_dot="AzureWebJobs.InvoiceMcpOAuthCleanup.Disabled"
            cleanup_underscore="AzureWebJobs_InvoiceMcpOAuthCleanup_Disabled"
            cleanup="INVOICEMCPOAUTHOPTIONS__CLEANUPENABLED"
            snapshot=exercise()
            self.assertEqual("false",snapshot[module.setting_key(cleanup_dot)])
            self.assertEqual("false",snapshot[module.setting_key(cleanup_underscore)])
            exercise(signed=True)
            exercise(enabled=False)
            snapshot=exercise(enabled=False,change=lambda x:x.update({
                cleanup:"false",cleanup_dot:"true",cleanup_underscore:"true"}))
            self.assertEqual("true",snapshot[module.setting_key(cleanup_dot)])
            self.assertEqual("true",snapshot[module.setting_key(cleanup_underscore)])
            for missing in (cleanup_dot,cleanup_underscore,cleanup):
                exercise(change=lambda x,k=missing:x.pop(k),valid=False)
            for changed in ({cleanup_dot:"true"}, {cleanup_underscore:"true"},
                            {cleanup_dot:"true",cleanup_underscore:"true"},
                            {cleanup:"invalid"}, {cleanup_dot:"not-boolean"},
                            {cleanup:"false",cleanup_dot:"true",cleanup_underscore:"true"},
                            {cleanup_dot.lower():"false"},
                            {"KV_"+cleanup_dot:"false"},
                            {"AzureWebJobs.InvoiceMcpOAuthCleanup_Disabled":"false"}):
                exercise(change=lambda x,v=changed:x.update(v),valid=False)
            exercise(signed=True,stage="prod",valid=False)
            for field,value in (("CLIENTS__1__CLIENTID","https://other.example.invalid/client"),("CLIENTS__1__REDIRECTURIS__0","https://other.example.invalid/callback"),
                                ("CLIENTS__1__ALLOWEDSCOPES","invoicing.mcp.issue"),("CLIENTS__1__CLIENTSECRETSHA256","3"*64),
                                ("SIGNINGKEY","synthetic-not-versioned-key")):
                exercise(signed=True,change=lambda v,k=field,x=value:v.update({"INVOICEMCPOAUTHOPTIONS__"+k:x}),valid=False)
            exercise(signed=True,metadata_change=lambda x:x.pop("token_endpoint_auth_signing_alg_values_supported"),valid=False)
            exercise(signed=True,metadata_change=lambda x:x.update(client_id_metadata_document_supported=False),valid=False)
            exercise(metadata_change=lambda x:x.update(client_id_metadata_document_supported=False),valid=False)
            exercise(signed=True,resource_change=lambda x:x.update(resource="https://other.example.invalid/mcp"),valid=False)
            exercise(change=lambda x:x.update({"InvoiceMcpOAuthOptions:Enabled":"true"}),valid=False)
            known={"AzureFunctionsJobHost__extensions__serviceBus__autoCompleteMessages":"true",
                   "AzureFunctionsJobHost__extensions__serviceBus__prefetchCount":"5",
                   "AzureWebJobs.FictionalCleanup.Disabled":"false",
                   "NotificationQueueOptions__fullyQualifiedNamespace":"fictional.servicebus.windows.net",
                   "NotificationQueueOptions__credential":"managedidentity",
                   "NotificationQueueOptions__clientId":"11111111-1111-4111-8111-111111111111"}
            snapshot=exercise(change=lambda x:x.update(known))
            for name,value in known.items():
                self.assertEqual(value,snapshot[module.setting_key(name)])
            exercise(change=lambda x:x.update({"AzureFunctionsJobHost__extensions__serviceBus__unclassified":"x"}),valid=False)
            exercise(change=lambda x:x.update({"AzureWebJobsServiceBus":"fictional-unclassified-connection"}),valid=False)
            exercise(change=lambda x:x.update({"NotificationQueueOptions__fullyQualifiedNamespace":"not-a-namespace"}),valid=False)
            exercise(change=lambda x:x.update({"AzureFunctionsJobHost__extensions__serviceBus__autoCompleteMessages":"invalid"}),valid=False)
            exercise(change=lambda x:x.update({"AzureWebJobs.InvoiceMcp.Disabled":"true"}),valid=False)
            for name in ("AzureWebJobs__InvoiceMcp__Disabled","AzureWebJobs.InvoiceMcp_Disabled",
                         "AzureWebJobs:InvoiceMcp:Disabled","AzureWebJobs._InvoiceMcp.Disabled"):
                exercise(change=lambda x,k=name:x.update({k:"true"}),valid=False)
            exercise(change=lambda x:x.update({"AzureWebJobs.FictionalCleanup.Disabled":"false",
                                               "AzureWebJobs_FictionalCleanup_Disabled":"false"}),valid=False)

    def test_reviewed_cleanup_disabled_setting_pair_matches_bicep(self):
        source=(Path(__file__).resolve().parents[1]/"infra/main.bicep").read_text()
        expected={"AzureWebJobs.InvoiceMcpOAuthCleanup.Disabled",
                  "AzureWebJobs_InvoiceMcpOAuthCleanup_Disabled"}
        self.assertEqual({module.setting_key(name) for name in expected},module.OAUTH_CLEANUP_DISABLED_KEYS)
        for name in expected:
            expression=re.findall(r"name:\s*'"+re.escape(name)+r"'\s+value:\s*([^\r\n]+)",source)
            self.assertEqual(["invoiceMcpOAuthCleanupEnabled ? 'false' : 'true'"],expression)

    def test_changed_configuration_after_restore_is_not_reported_as_success(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback")
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",side_effect=[{"same":"old"},{"same":"old"},{"same":"new"}]), \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(1,module.main(settings,p,q,report,False))
                deploy.assert_called_once()
            self.assertIn("changed",json.loads(report.read_text())["reason"])


class RollbackAzdBoundaryTests(unittest.TestCase):
    @staticmethod
    def fixture():
        return {"GITHUB_ACTIONS":"true","GITHUB_REF":"refs/heads/main",
                "AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-test",
                "AZURE_SUBSCRIPTION_ID":"11111111-1111-4111-8111-111111111111",
                "AZURE_LOCATION":"westus2","ACTIONS_ID_TOKEN_REQUEST_TOKEN":"fictional-context",
                "ACTIONS_ID_TOKEN_REQUEST_URL":"https://fictional.example.invalid/request"}

    def test_missing_federation_context_refuses_before_any_azd_invocation(self):
        for name in ("ACTIONS_ID_TOKEN_REQUEST_TOKEN","ACTIONS_ID_TOKEN_REQUEST_URL"):
            with self.subTest(name=name),patch.object(module.subprocess,"run") as run:
                values=self.fixture()
                del values[name]
                with self.assertRaisesRegex(custody.CustodyError,"^reviewed hosted AZD OIDC request context is unavailable$"):
                    module.deploy_exact(values,"test",Path("fictional.zip"),Mock(storageContract=1),Mock(storageContract=1),{})
                run.assert_not_called()

    def test_exact_commands_and_raw_output_suppression(self):
        values=self.fixture()
        path=Path("fictional.zip")
        manifest,predecessor=Mock(storageContract=1),Mock(storageContract=1)
        with patch.object(module.subprocess,"run") as run,patch.object(module,"await_restored_release") as health, \
             patch.object(module,"require_observed_release"),patch.object(module,"compatible_configuration",return_value={}):
            module.deploy_exact(values,"test",path,manifest,predecessor,{})
        self.assertEqual(3,len(run.call_args_list))
        self.assertEqual([
            ["azd","env","new","test","--subscription",values["AZURE_SUBSCRIPTION_ID"],"--location","westus2","--no-prompt"],
            ["azd","env","set","AZURE_RESOURCE_GROUP",values["AZURE_RESOURCE_GROUP"],"--environment","test","--no-prompt"],
            ["azd","deploy","niobiuminvoicing","--from-package",str(path),"--environment","test","--no-prompt"]
        ],[call.args[0] for call in run.call_args_list])
        for call in run.call_args_list:
            self.assertEqual(dict(check=True,env=values,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL),call.kwargs)
        self.assertEqual(2,manifest.verify_file.call_count)
        health.assert_called_once_with("test",manifest,predecessor)

    def test_fixed_step_errors_never_include_raw_cli_content_and_stop(self):
        values=self.fixture()
        for index,step in enumerate(("environment creation","resource group binding","package deployment")):
            with self.subTest(step=step):
                error=subprocess.CalledProcessError(7,["fictional-command"],output="private fixture",stderr="private fixture")
                with patch.object(module.subprocess,"run",side_effect=[None]*index+[error]) as run, \
                     patch.object(module,"await_restored_release") as health,patch.object(module,"require_observed_release"), \
                     patch.object(module,"compatible_configuration",return_value={}):
                    with self.assertRaises(custody.CustodyError) as rejected:
                        module.deploy_exact(values,"test",Path("fictional.zip"),Mock(storageContract=1),Mock(storageContract=1),{})
                    self.assertEqual(f"rollback AZD {step} failed (exit 7)",str(rejected.exception))
                    self.assertEqual(index+1,run.call_count)
                    health.assert_not_called()
        with patch.object(module.subprocess,"run",side_effect=OSError("private fixture")), \
             patch.object(module,"await_restored_release") as health,patch.object(module,"require_observed_release"), \
             patch.object(module,"compatible_configuration",return_value={}):
            with self.assertRaisesRegex(custody.CustodyError,"^rollback AZD environment creation could not start$"):
                module.deploy_exact(values,"test",Path("fictional.zip"),Mock(storageContract=1),Mock(storageContract=1),{})
            health.assert_not_called()

    def test_post_deployment_identity_failure_is_distinct_not_success(self):
        with patch.object(module.subprocess,"run"),patch.object(module,"await_restored_release",side_effect=SystemExit("private fixture")), \
             patch.object(module,"require_observed_release"),patch.object(module,"compatible_configuration",return_value={}):
            with self.assertRaisesRegex(custody.CustodyError,"^rollback deployed package identity could not be verified$"):
                module.deploy_exact(self.fixture(),"test",Path("fictional.zip"),Mock(storageContract=1),Mock(storageContract=1),{})


    def test_historical_guard_refuses_restored_pair_and_last_minute_drift_before_deployment(self):
        values=self.fixture(); path=Path("fictional.zip")
        with patch.object(module.subprocess,"run") as run,patch.object(module,"require_observed_release") as observed:
            with self.assertRaisesRegex(custody.CustodyError,"historical predecessor only"):
                module.deploy_exact(values,"test",path,Mock(storageContract=2),Mock(storageContract=2),{})
            run.assert_not_called();observed.assert_not_called()
        manifest,predecessor=Mock(storageContract=1),Mock(storageContract=1)
        with patch.object(module.subprocess,"run") as run,patch.object(module,"require_observed_release"), \
             patch.object(module,"compatible_configuration",return_value={"changed":"fixture"}):
            with self.assertRaisesRegex(custody.CustodyError,"changed before rollback deployment"):
                module.deploy_exact(values,"test",path,manifest,predecessor,{})
            self.assertEqual(2,run.call_count)
            self.assertTrue(all(call.args[0][1]=="env" for call in run.call_args_list))
        with patch.object(module.subprocess,"run") as run,patch.object(module,"compatible_configuration",return_value={}), \
             patch.object(module,"require_observed_release",side_effect=[None,custody.CustodyError("running package verification failed (contract_mismatch)")]):
            with self.assertRaisesRegex(custody.CustodyError,"contract_mismatch"):
                module.deploy_exact(values,"test",path,manifest,predecessor,{})
            self.assertEqual(2,run.call_count)


class RestoredReadinessTests(unittest.TestCase):
    # Every sample is fictional. No client, Azure, subprocess or deployment.
    def setUp(self):
        self.target=Mock(source="a"*40,publisher="b"*40,run=123,attempt=2,wire=2,privatePersistence=1,storageContract=1)
        self.predecessor=Mock(source="c"*40,publisher="d"*40,run=122,attempt=1,wire=2,privatePersistence=1,storageContract=1)

    @staticmethod
    def ready(manifest,**updates):
        return module.delivery.PublicObservation(module.delivery.PublicResponseKind.HTTP,200,{"status":"ready","commit":manifest.source,"releaseRun":str(manifest.run),
                     "releaseAttempt":str(manifest.attempt),"releasePublisher":manifest.publisher,
                     "billeeWireVersion":manifest.wire,"privatePersistenceVersion":manifest.privatePersistence,
                     "mcpOAuthChallengeVersion":1}|updates)

    @staticmethod
    def http(status,body=None):
        return module.delivery.PublicObservation(module.delivery.PublicResponseKind.HTTP,status,body)

    @staticmethod
    def unavailable():
        return module.delivery.PublicObservation(module.delivery.PublicResponseKind.UNAVAILABLE)

    @staticmethod
    def invalid():
        return module.delivery.PublicObservation(module.delivery.PublicResponseKind.INVALID)

    def fake_clock(self):
        elapsed=[0]
        clock=Mock()
        clock.monotonic.side_effect=lambda:elapsed[0]
        clock.sleep.side_effect=lambda seconds:elapsed.__setitem__(0,elapsed[0]+seconds)
        return clock,elapsed

    def test_only_three_consecutive_target_ready_after_exact_predecessor_or_transient(self):
        target=self.ready(self.target)
        predecessor=self.ready(self.predecessor)
        samples=[target,predecessor,target,self.http(503),target,self.unavailable(),target,target,target]
        clock,elapsed=self.fake_clock()
        with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",side_effect=samples) as observe:
            module.await_restored_release("test",self.target,self.predecessor)
        self.assertEqual(9,observe.call_count)
        self.assertEqual(40,elapsed[0])
        self.assertTrue(all(call.args==("test","/health") and call.kwargs=={"timeout":10} for call in observe.call_args_list))

    def test_wrong_identity_or_contract_is_immediate_refusal_not_retry(self):
        cases=(
            (self.ready(self.target,commit="e"*40),"unexpected_release"),
            (self.ready(self.target,releaseRun="124"),"unexpected_release"),
            (self.ready(self.target,billeeWireVersion=1),"contract_mismatch"),
            (self.ready(self.target,privatePersistenceVersion=True),"contract_mismatch"),
            (self.ready(self.predecessor,mcpOAuthChallengeVersion=2),"contract_mismatch"),
            (self.ready(self.target,releasePublisher="PRIVATE BODY"),"invalid_health"),
            (self.http(200,{"status":"ready"}),"invalid_health"),
            (self.http(200,{"status":"unexpected","commit":"PRIVATE BODY"}),"invalid_health"),
            (self.http(403),"invalid_health"),
            (self.http(302),"invalid_health"),
            (self.invalid(),"invalid_health"),
        )
        for sample,category in cases:
            with self.subTest(category=category):
                clock,_=self.fake_clock()
                with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",return_value=sample) as observe:
                    with self.assertRaisesRegex(custody.CustodyError,("^"+re.escape(f"rollback target readiness refused ({category})")+"$")):
                        module.await_restored_release("test",self.target,self.predecessor)
                observe.assert_called_once_with("test","/health",timeout=10)
                clock.sleep.assert_not_called()

    def test_case_alias_of_critical_health_key_is_never_historical_ready(self):
        for manifest in (self.target,self.predecessor):
            for field,value in (("InvoiceIdAdmissionContract","2"),("INVOICEIDADMISSIONCONTRACT",None),("ReleasePublisher",manifest.publisher),("BilleeWireVersion",2)):
                sample=self.ready(manifest,**{field:value})
                self.assertIs(module.classify_release_health(200,sample.body,self.target,self.predecessor),module.ReleaseObservation.CONTRACT_MISMATCH)
                clock,_=self.fake_clock()
                with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",return_value=sample):
                    with self.assertRaisesRegex(custody.CustodyError,"contract_mismatch"):
                        module.await_restored_release("test",self.target,self.predecessor)

    def test_any_present_writer_marker_refuses_historical_exact_current_and_postdeploy(self):
        for manifest in (self.target,self.predecessor):
            for marker in (None,"2","1","unknown",2,1,False,[]):
                with self.subTest(marker=marker,source=manifest.source):
                    sample=self.ready(manifest,invoiceIdAdmissionContract=marker)
                    self.assertIs(module.classify_release_health(200,sample.body,self.target,self.predecessor),module.ReleaseObservation.CONTRACT_MISMATCH)
                    clock,_=self.fake_clock()
                    with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",return_value=sample) as observe:
                        with self.assertRaisesRegex(custody.CustodyError,"contract_mismatch"):
                            module.await_restored_release("test",self.target,self.predecessor)
                        observe.assert_called_once();clock.sleep.assert_not_called()
        self.target.storageContract=2
        with patch.object(module.delivery,"strict_public_response") as observe:
            with self.assertRaisesRegex(custody.CustodyError,"historical predecessor only"):
                module.observe_release("test",self.target,self.predecessor)
            observe.assert_not_called()

    def test_timeout_stops_even_if_never_ready_and_reports_fixed_category(self):
        clock,elapsed=self.fake_clock()
        with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",return_value=self.unavailable()) as observe:
            with self.assertRaisesRegex(custody.CustodyError,"^rollback target stable readiness timed out \\(transport_unavailable\\)$"):
                module.await_restored_release("test",self.target,self.predecessor)
        self.assertEqual(600,elapsed[0])
        self.assertEqual(120,observe.call_count)

    def test_sample_completing_after_deadline_does_not_accept(self):
        clock,elapsed=self.fake_clock()
        target=self.ready(self.target)
        def delayed(*args,**kwargs):
            elapsed[0]+=200
            return target
        with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",side_effect=delayed):
            with self.assertRaisesRegex(custody.CustodyError,"^rollback target stable readiness timed out \\(target_ready\\)$"):
                module.await_restored_release("test",self.target,self.predecessor)

    def test_final_independent_read_never_accepts_predecessor_or_stale_contract(self):
        for sample,category in ((self.ready(self.predecessor),"unexpected_release"),
                                (self.ready(self.target,privatePersistenceVersion=2),"contract_mismatch"),
                                (self.unavailable(),"transport_unavailable"),(self.invalid(),"invalid_health")):
            with self.subTest(category=category),patch.object(module.delivery,"strict_public_response",return_value=sample) as observe:
                with self.assertRaisesRegex(custody.CustodyError,("^"+re.escape(f"running package verification failed ({category})")+"$")):
                    module.require_observed_release("test",self.target)
                observe.assert_called_once_with("test","/health",timeout=10)
        with patch.object(module.delivery,"strict_public_response",return_value=self.ready(self.target)) as observe:
            module.require_observed_release("test",self.target)
            observe.assert_called_once_with("test","/health",timeout=10)

    def test_last_admitted_socket_timeout_uses_remaining_budget(self):
        clock,elapsed=self.fake_clock()
        seen=[]
        def late_predecessor(*args,timeout):
            seen.append(timeout)
            if len(seen)==1:
                elapsed[0]+=593
            else:
                elapsed[0]+=2
            return self.ready(self.predecessor)
        with patch.object(module,"time",clock),patch.object(module.delivery,"strict_public_response",side_effect=late_predecessor):
            with self.assertRaisesRegex(custody.CustodyError,r"^rollback target stable readiness timed out \(predecessor_ready\)$"):
                module.await_restored_release("test",self.target,self.predecessor)
        self.assertEqual([10,2],seen)
        self.assertEqual(600,elapsed[0])


class PublicTransportObservationTests(unittest.TestCase):
    # Actual shared parser and request boundary; wholly mocked opener.
    def setUp(self):
        self.delivery=module.delivery
        self.url="https://"+self.delivery.HOSTS["test"]+"/health"

    def response(self,body,*,url=None,status=200,content_type="application/json"):
        response=MagicMock()
        response.__enter__.return_value=response
        response.geturl.return_value=url or self.url
        response.status=status
        response.read.return_value=body
        response.headers.get_content_type.return_value=content_type
        opener=Mock()
        opener.open.return_value=response
        return opener,response

    def test_strict_http_success_exact_transport_and_bounded_read(self):
        opener,response=self.response(b'{"status":"ready"}')
        with patch.object(self.delivery.request,"build_opener",return_value=opener):
            observed=self.delivery.strict_public_response("test","/health",timeout=2.5)
        self.assertEqual(self.delivery.PublicObservation(self.delivery.PublicResponseKind.HTTP,200,{"status":"ready"}),observed)
        response.read.assert_called_once_with(4097)
        sent=opener.open.call_args.args[0]
        self.assertEqual(self.url,sent.full_url)
        self.assertEqual("application/json",sent.get_header("Accept"))
        self.assertEqual("no-cache",sent.get_header("Cache-control"))
        self.assertEqual({"timeout":2.5},opener.open.call_args.kwargs)

    def test_malformed_success_and_off_origin_are_invalid_not_unavailable(self):
        specimens=(
            (b'{broken',{}),
            (b'{"status":"ready","status":"ready"}',{}),
            (b'{"a":{"k":1,"k":2}}',{}),
            (b'{"commit":NaN}',{}),
            (b'['*1600+b']'*1600,{}),
            (b' '*4097,{}),
            (b'{"status":"ready"}',{"url":"https://fictional.example.invalid/health"}),
            (b'{"status":"ready"}',{"content_type":"text/html"}),
        )
        for body,options in specimens:
            with self.subTest(options=options,bytes=len(body)):
                opener,_=self.response(body,**options)
                with patch.object(self.delivery.request,"build_opener",return_value=opener):
                    observed=self.delivery.strict_public_response("test","/health")
                self.assertEqual(self.delivery.PublicObservation(self.delivery.PublicResponseKind.INVALID),observed)
        opener,_=self.response(b'null')
        with patch.object(self.delivery.request,"build_opener",return_value=opener):
            selected=Mock(source="a"*40,publisher="b"*40,run=1,attempt=1,wire=2,privatePersistence=1,storageContract=1)
            self.assertIs(module.ReleaseObservation.INVALID,module.observe_release("test",selected))

    def test_only_classified_transient_transport_is_unavailable(self):
        transient=(TimeoutError("private"),ConnectionResetError("private"),
                   error.URLError(socket.gaierror(socket.EAI_AGAIN,"private")),
                   error.URLError(OSError(errno.EHOSTUNREACH,"private")))
        invalid=(error.URLError(ssl.SSLCertVerificationError("private")),
                 error.URLError(socket.gaierror(socket.EAI_NONAME,"private")),
                 error.URLError("unknown private failure"),
                 http.client.IncompleteRead(b"private"), ValueError("private"))
        for symptoms,kind in ((transient,self.delivery.PublicResponseKind.UNAVAILABLE),
                              (invalid,self.delivery.PublicResponseKind.INVALID)):
            for failure in symptoms:
                with self.subTest(failure=type(failure).__name__):
                    opener=Mock()
                    opener.open.side_effect=failure
                    with patch.object(self.delivery.request,"build_opener",return_value=opener):
                        observed=self.delivery.strict_public_response("test","/health")
                    self.assertEqual(self.delivery.PublicObservation(kind),observed)

    def test_exact_http_error_keeps_status_without_reading_body(self):
        for url,kind,status in ((self.url,self.delivery.PublicResponseKind.HTTP,503),
                                ("https://fictional.example.invalid/health",self.delivery.PublicResponseKind.INVALID,None)):
            payload=io.BytesIO(b"private")
            opener=Mock()
            opener.open.side_effect=error.HTTPError(url,503,"private",{},payload)
            with patch.object(self.delivery.request,"build_opener",return_value=opener):
                observed=self.delivery.strict_public_response("test","/health")
            self.assertEqual(self.delivery.PublicObservation(kind,status),observed)
            self.assertTrue(payload.closed)

    def test_legacy_public_response_remains_compatible(self):
        for body,options,expected in ((b'{"a":1,"a":2}',{},(200,{"a":2})),
                                      (b'{broken',{},(None,None)),
                                      (b' '*4097,{},(None,None)),
                                      (b'{}',{"url":"https://fictional.example.invalid/health"},(None,None))):
            opener,_=self.response(body,**options)
            with patch.object(self.delivery.request,"build_opener",return_value=opener):
                self.assertEqual(expected,self.delivery.public_response("test","/health"))
            self.assertEqual({"timeout":10},opener.open.call_args.kwargs)
        with patch.object(self.delivery.request,"build_opener") as opener:
            for timeout in (0,11,True):
                with self.assertRaises(SystemExit):
                    self.delivery.strict_public_response("test","/health",timeout=timeout)
            opener.assert_not_called()


if __name__=="__main__":
    unittest.main()

