"""Mocked release reconciliation only. No live Azure or session operation."""
import base64
from contextlib import redirect_stdout
import hashlib
import importlib.util
from io import StringIO
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4

spec=importlib.util.spec_from_file_location("release_reconciliation",Path(__file__).with_name("oauth-release-reconciliation.py"))
audit=importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)
# While the reviewed replacement publisher is staged, validate its exact
# inert source rather than requiring the active predecessor to understand
# the not-yet-enabled signed registry. After activation use the active file.
staged=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/deployment_identity.py"
if staged.is_file():
    source=importlib.util.spec_from_file_location("staged_delivery",staged)
    audit.delivery=importlib.util.module_from_spec(source)
    source.loader.exec_module(audit.delivery)

SUB=str(uuid4())
TENANT=str(uuid4())
APP=str(uuid4())
SECRET="synthetic-only-1234567890-1234567890"
SIGNING=base64.b64encode(b"synthetic-key-bytes-not-a-real-key!").decode()
STAGE="test"
ORIGIN="https://test.api.invoicing.niobium.co.nz"
HEAD="a"*40
KEY_REF="https://niobiuminvoicing-kv-test.vault.azure.net/secrets/INVOICEMCPOAUTHOPTIONS--SIGNINGKEY/"+"b"*32
DIGEST=hashlib.sha256(SECRET.encode()).hexdigest()
ENV=dict(AZURE_ENV_NAME="test",AZURE_RESOURCE_GROUP="rg-niobium-invoicing-test",CUSTOM_DOMAIN_NAME=audit.delivery.HOSTS["test"],
         AZURE_SUBSCRIPTION_ID=SUB,AZURE_TENANT_ID=TENANT,SourceRevisionId=HEAD,REVIEWED_MCP_WIRE_VERSION="2",
         MCP_OAUTH_ACCESS="read",MCP_OAUTH_WORKFLOW_PERMISSIONS="",MCP_OAUTH_CLIENT_ID="synthetic-client",
         MCP_OAUTH_CALLBACK="https://chatgpt.com/connector/synthetic",MCP_OAUTH_CLIENT_SECRET=SECRET,MCP_OAUTH_SIGNING_KEY=SIGNING,
         REVIEWED_CLIENT_DIGEST=DIGEST,REVIEWED_KEY_REFERENCE=KEY_REF,
         AZURE_STORAGE_KEY="synthetic-never-forward",RECONCILE_INCOMPATIBLE_SESSIONS="false",
         GITHUB_RUN_ID="123",GITHUB_RUN_ATTEMPT="1")
PROJECTED={"APPSETTING_INVOICEIDENTITYOPTIONS__APPLICATIONS__0":APP}|audit.delivery.oauth_settings(ENV,DIGEST,KEY_REF)
COMPAT=dict(RECONCILE_CONTRACT_CLASSIFICATION="compatible",RECONCILE_CONTRACT_SHA256="c"*64,
            RECONCILE_CONTRACT_BASELINE="d"*40,RECONCILE_CONTRACT_SOURCE=HEAD)
SOURCE_PROOF=dict(classification="compatible",reportSha256="c"*64,baseline="d"*40,source=HEAD)
CLIENT_PROOF="e"*64
INTENT=dict(stage="test",operation="revoke",status="intent",source=HEAD,run=123,attempt=1,
            sourceCompatibility=SOURCE_PROOF,representativeClientProofSha256=CLIENT_PROOF)
INTENT_BYTES=(json.dumps(INTENT,sort_keys=True,separators=(",",":"))+"\n").encode()
INTENT_DIGEST=hashlib.sha256(INTENT_BYTES).hexdigest()


def result(value):
    return subprocess.CompletedProcess([],0,json.dumps(value).encode())


def receipt(operation="inspect",revoked=0):
    return {"status":"completed","stage":"test","operation":operation,"report":{
        "examined":3,"compatible":1,"unknownCredentialBinding":1,"incompatible":1,"revoked":revoked,
        "inactive":0,"failed":0,"failure":"None","complete":True}}


class ReleaseReconciliationTests(unittest.TestCase):
    def test_policy_uses_exact_release_versioned_reference_and_current_consent(self):
        with patch.object(audit,"selected_account",return_value=TENANT),patch.object(audit,"health_and_discovery") as health,\
                patch.object(audit,"verify_effective_policy",return_value=300) as policy_read,\
                patch.object(audit.delivery,"user_settings",return_value={"APPSETTING_INVOICEIDENTITYOPTIONS__APPLICATIONS__0":APP}):
            policy=audit.prepare_policy(ENV)
            self.assertEqual(policy["stage"],"test")
            self.assertEqual(policy["expectedCommit"],HEAD)
            self.assertEqual(policy["applications"],[APP])
            self.assertEqual(policy["clients"][0]["allowedScopes"],"invoicing.mcp.read")
            self.assertEqual(policy["clients"][0]["clientSecretSha256"],DIGEST)
            self.assertEqual(policy_read.call_args.args[1]["APPSETTING_INVOICEMCPOAUTHOPTIONS__SIGNINGKEY"],f"@Microsoft.KeyVault(SecretUri={KEY_REF})")
            health.assert_called_once_with("test",HEAD,False)
            with self.assertRaises(SystemExit):
                audit.prepare_policy(ENV|dict(REVIEWED_CLIENT_DIGEST="a"*64))
            with self.assertRaises(SystemExit):
                audit.prepare_policy(ENV|dict(REVIEWED_KEY_REFERENCE=KEY_REF.replace("-test","-prod")))
            with self.assertRaises(SystemExit):
                audit.prepare_policy(ENV|dict(MCP_OAUTH_ACCESS="disabled"))
            signed=audit.prepare_policy(ENV|dict(MCP_OAUTH_TEST_SIGNED_CHATGPT="true"))
            self.assertEqual(len(signed["clients"]),2)
            self.assertEqual(signed["clients"][0],policy["clients"][0])
            self.assertEqual(signed["clients"][1],dict(clientId="https://chatgpt.com/oauth/client.json",
                type="ChatGptClientMetadataDocument",redirectUris=["https://chatgpt.com/connector_platform_oauth_redirect"],
                allowedScopes="invoicing.mcp.read"))

    def test_effective_policy_requires_all_exact_settings_and_no_old_client(self):
        actual={k.removeprefix("APPSETTING_"):v for k,v in PROJECTED.items()}
        def verify(settings,names=None):
            with patch.object(audit.subprocess,"run",side_effect=[
                    result(names if names is not None else list(settings)),result([dict(name=k,value=v) for k,v in settings.items()])
                ]) as run:
                answer=audit.verify_effective_policy(ENV,PROJECTED)
                self.assertEqual(answer,300)
                for call in run.call_args_list:
                    self.assertIn("niobiuminvoicing-func-test",call.args[0])
                    self.assertNotIn("MCP_OAUTH_SIGNING_KEY",call.kwargs["env"])
                    self.assertNotIn("AZURE_STORAGE_KEY",call.kwargs["env"])
        verify(actual)
        for changed in (actual|{"INVOICEMCPOAUTHOPTIONS__CLIENTS__1__CLIENTID":"retired"},
                        actual|{"INVOICEMCPOAUTHOPTIONS__CLIENTS__0__CLIENTSECRETSHA256":"wrong"},
                        actual|{"INVOICEMCPOAUTHOPTIONS__SIGNINGKEY":"wrong"},
                        actual|{"INVOICEMCPOAUTHOPTIONS__ACCESSTOKENLIFETIMESECONDS":"120"},
                        actual|{audit.delivery.FENCE:"true"}):
            with self.assertRaises(SystemExit):
                verify(changed)
        with self.assertRaises(SystemExit):
            verify(actual,list(actual)+["InvoiceIdentityOptions:Applications:0"])

    def test_exact_release_health_and_refresh_discovery_required(self):
        metadata={"issuer":ORIGIN,"token_endpoint":ORIGIN+"/oauth/token","revocation_endpoint":ORIGIN+"/oauth/revoke",
                  "grant_types_supported":["authorization_code","refresh_token"],
                  "token_endpoint_auth_methods_supported":["client_secret_basic","client_secret_post"]}
        with patch.object(audit.delivery,"deployed_identity",return_value=(2,HEAD)),\
                patch.object(audit.delivery,"public_response",side_effect=[(200,metadata),(401,None)]):
            audit.health_and_discovery("test",HEAD)
        signed=metadata|{"token_endpoint_auth_methods_supported":["client_secret_basic","client_secret_post","private_key_jwt"],
                         "client_id_metadata_document_supported":True,"token_endpoint_auth_signing_alg_values_supported":["RS256"]}
        with patch.object(audit.delivery,"deployed_identity",return_value=(2,HEAD)),\
                patch.object(audit.delivery,"public_response",side_effect=[(200,signed),(401,None)]):
            audit.health_and_discovery("test",HEAD,True)
        with patch.object(audit.delivery,"deployed_identity",return_value=(2,"b"*40)):
            with self.assertRaises(SystemExit):
                audit.health_and_discovery("test",HEAD)
        with patch.object(audit.delivery,"deployed_identity",return_value=(2,HEAD)),\
                patch.object(audit.delivery,"public_response",return_value=(200,metadata|{"grant_types_supported":["authorization_code"]})):
            with self.assertRaises(SystemExit):
                audit.health_and_discovery("test",HEAD)

    def test_explicit_revoke_flag_and_stdin_do_not_leak_or_run_when_not_selected(self):
        policy={"stage":"test","signingKey":SIGNING,"clients":[{"clientSecretSha256":DIGEST}]}
        with patch.object(audit,"prepare_policy") as prepare,patch.object(audit.subprocess,"run") as run:
            with self.assertRaises(SystemExit):
                audit.run(ENV,"revoke")
            prepare.assert_not_called();run.assert_not_called()
        for operation,flag,revoked in (("inspect","false",0),("revoke","true",1)):
            with patch.object(audit,"require_verified_client_reconnect",return_value=CLIENT_PROOF),\
                    patch.object(audit,"prepare_policy",return_value=policy) as prepare,\
                    patch.object(audit.subprocess,"run",return_value=result(receipt(operation,revoked))) as run,\
                    patch.object(audit,"AzureCustody") as custody,redirect_stdout(StringIO()) as output:
                environment=ENV|dict(RECONCILE_INCOMPATIBLE_SESSIONS=flag)
                if operation=="revoke":
                    environment|=COMPAT
                self.assertEqual(audit.run(environment,operation),0)
                self.assertEqual(prepare.call_count,2)
                self.assertEqual(json.loads(run.call_args.kwargs["input"]),policy)
                self.assertNotIn(SIGNING,repr(run.call_args.args))
                self.assertNotIn("MCP_OAUTH_SIGNING_KEY",run.call_args.kwargs["env"])
                self.assertNotIn("AZURE_STORAGE_KEY",run.call_args.kwargs["env"])
                self.assertNotIn(SIGNING,output.getvalue())
                self.assertNotIn(DIGEST,output.getvalue())
                private=receipt(operation,revoked)
                if operation=="revoke":
                    private["sourceCompatibility"]=SOURCE_PROOF
                    private["intentSha256"]=INTENT_DIGEST
                    intent=custody.return_value.create_once.call_args.args
                    self.assertEqual(intent[0],f"oauth-reconciliation/{HEAD}/123-1-revoke-intent.json")
                    self.assertEqual(intent[2:],(len(INTENT_BYTES),INTENT_DIGEST,"application/json"))
                else:
                    custody.return_value.create_once.assert_not_called()
                raw=(json.dumps(private,sort_keys=True,separators=(",",":"))+"\n").encode()
                custody.return_value.private_container.assert_called_once()
                written=custody.return_value.write_once.call_args.args
                self.assertEqual(written[0],f"oauth-reconciliation/{HEAD}/123-1-{operation}.json")
                self.assertEqual(written[2:],(len(raw),hashlib.sha256(raw).hexdigest(),"application/json"))
                public=json.loads(output.getvalue())
                expected=dict(stage="test",operation=operation,status="completed",source=HEAD,
                              run=123,attempt=1,receiptSha256=hashlib.sha256(raw).hexdigest())
                if operation=="revoke":
                    expected["sourceCompatibility"]=SOURCE_PROOF
                    expected["intentSha256"]=INTENT_DIGEST
                self.assertEqual(public,expected)
                self.assertNotIn("examined",output.getvalue())
                self.assertNotIn("revoked",output.getvalue())

    def test_unverified_private_destination_blocks_session_operation(self):
        with patch.object(audit,"require_verified_client_reconnect",return_value=CLIENT_PROOF),\
                patch.object(audit,"prepare_policy",return_value={"stage":"test"}),\
                patch.object(audit,"AzureCustody") as custody,patch.object(audit.subprocess,"run") as run:
            custody.return_value.private_container.side_effect=audit.CustodyError("private destination missing")
            with self.assertRaisesRegex(SystemExit,"no session operation started"):
                audit.run(ENV|COMPAT|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true"),"revoke")
            run.assert_not_called()

    def test_unverified_client_reconnect_refuses_before_azure_or_session_access(self):
        with patch.object(audit,"prepare_policy") as prepare,patch.object(audit,"AzureCustody") as custody,\
                patch.object(audit.subprocess,"run") as run:
            with self.assertRaisesRegex(SystemExit,"Reconnect readiness unverified"):
                audit.run(ENV|COMPAT|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true"),"revoke")
            prepare.assert_not_called();custody.assert_not_called();run.assert_not_called()

    def test_readable_private_container_but_intent_write_denied_refuses_all_mutation(self):
        with patch.object(audit,"require_verified_client_reconnect",return_value=CLIENT_PROOF),\
                patch.object(audit,"prepare_policy",return_value={"stage":"test"}),\
                patch.object(audit,"AzureCustody") as custody,patch.object(audit.subprocess,"run") as run:
            custody.return_value.create_once.side_effect=audit.CustodyError("synthetic blocked write")
            with self.assertRaisesRegex(SystemExit,"no session operation started"):
                audit.run(ENV|COMPAT|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true"),"revoke")
            custody.return_value.private_container.assert_called_once()
            custody.return_value.create_once.assert_called_once()
            custody.return_value.write_once.assert_not_called();run.assert_not_called()

    def test_lost_process_outcome_after_verified_intent_records_indeterminate_result(self):
        sequences=[]
        with patch.object(audit,"require_verified_client_reconnect",return_value=CLIENT_PROOF),\
                patch.object(audit,"prepare_policy",return_value={"stage":"test"}),\
                patch.object(audit,"AzureCustody") as custody,patch.object(audit.subprocess,"run") as run,\
                redirect_stdout(StringIO()) as output:
            custody.return_value.create_once.side_effect=lambda *a:sequences.append("intent-readback")
            def lost(*args,**kwargs):
                sequences.append("process-interrupted")
                raise subprocess.TimeoutExpired("synthetic",660)
            run.side_effect=lost
            def outcome(*args):
                sequences.append("outcome-readback")
                recorded=json.loads(args[1].read_text())
                self.assertEqual(recorded["status"],"interrupted")
                self.assertIsNone(recorded["report"])
                self.assertEqual(recorded["intentSha256"],INTENT_DIGEST)
            custody.return_value.write_once.side_effect=outcome
            self.assertEqual(audit.run(ENV|COMPAT|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true"),"revoke"),1)
            self.assertEqual(sequences,["intent-readback","process-interrupted","outcome-readback"])
            self.assertEqual(json.loads(output.getvalue())["status"],"interrupted")
            custody.return_value.write_once.side_effect=audit.CustodyError("synthetic failed outcome write")
            with self.assertRaisesRegex(SystemExit,"outcome could not be verified"):
                audit.run(ENV|COMPAT|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true"),"revoke")

    def test_source_compatibility_required_for_revoke_without_selecting_grants(self):
        selected=ENV|dict(RECONCILE_INCOMPATIBLE_SESSIONS="true")
        with patch.object(audit,"prepare_policy") as prepare,patch.object(audit.subprocess,"run") as run,\
                patch.object(audit,"AzureCustody") as custody:
            for invalid in ({}, COMPAT|dict(RECONCILE_CONTRACT_SOURCE="e"*40),
                            COMPAT|dict(RECONCILE_CONTRACT_BASELINE=HEAD),
                            COMPAT|dict(RECONCILE_CONTRACT_SHA256="invalid"),
                            COMPAT|dict(RECONCILE_CONTRACT_CLASSIFICATION="all")):
                with self.assertRaises(SystemExit):
                    audit.run(selected|invalid,"revoke")
            prepare.assert_not_called();run.assert_not_called();custody.assert_not_called()
        policy={"stage":"test","signingKey":SIGNING,"clients":[{"clientSecretSha256":DIGEST}]}
        for classification in ("compatible","review_required","breaking"):
            with patch.object(audit,"require_verified_client_reconnect",return_value=CLIENT_PROOF),\
                    patch.object(audit,"prepare_policy",return_value=policy),\
                    patch.object(audit.subprocess,"run",return_value=result(receipt("revoke",1))) as run,\
                    patch.object(audit,"AzureCustody"),redirect_stdout(StringIO()) as output:
                self.assertEqual(audit.run(selected|COMPAT|dict(RECONCILE_CONTRACT_CLASSIFICATION=classification),"revoke"),0)
                self.assertEqual(json.loads(run.call_args.kwargs["input"]),policy)
                self.assertEqual(json.loads(output.getvalue())["sourceCompatibility"]["classification"],classification)

    def test_staged_manual_workflow_only_compares_for_explicit_revocation(self):
        root=Path(__file__).resolve().parents[1]
        stage=root/".github/reviewed-pipelines/azure-deploy.yml"
        staged_workflow=stage if stage.is_file() else root/".github/workflows/azure-deploy.yml"
        text=staged_workflow.read_text()
        start=text.index("\n  manual-compatibility:")
        import re
        comparison=re.split(r"\n  [a-z][a-z-]+:",text[start+1:],maxsplit=1)[0]
        self.assertIn("needs.manual-source.outputs.revoke == 'true'",comparison)
        self.assertIn("uses: ./.github/workflows/mcp-release-compatibility.yml",comparison)
        self.assertIn("baseline_revision: ${{ needs.manual-source.outputs.baseline }}",comparison)
        self.assertNotIn("environment:",comparison)
        self.assertNotIn("id-token:",comparison)
        self.assertEqual(text.count("RECONCILE_CONTRACT_CLASSIFICATION: ${{ needs.manual-compatibility.outputs.classification }}"),2)
        self.assertEqual(text.count("RECONCILE_CONTRACT_SHA256: ${{ needs.manual-compatibility.outputs.report_sha256 }}"),2)
        self.assertEqual(text.count("needs.manual-compatibility.result == 'success'"),2)
        self.assertEqual(len(re.findall(r"^      - \*manual_release_guard$",text,re.M)),4)
        self.assertEqual(text.count("*manual_reconcile_guard"),1)
        self.assertIn("Optional reconciliation requires the exact successful compatibility report before Azure operations.",text)
        self.assertIn("if (select === 'true' &&",text)

    def test_receipt_refuses_raw_or_inconsistent_output(self):
        for data in (receipt()|dict(raw="private"),receipt("inspect",1),
                     receipt()|dict(stage="prod"),receipt()|dict(report=None)):
            with self.assertRaises(SystemExit):
                audit.sanitized_receipt(json.dumps(data).encode(),"test","inspect")
        self.assertEqual(audit.sanitized_receipt(json.dumps(receipt()).encode(),"test","inspect"),receipt())
