"""Internal release helper: classify or invalidate proven incompatible OAuth refresh families.

No public operator endpoint, no storage key, no secret/row output. This is
called only by the reviewed deployment workflow *after* its exact release
verification. Ordinary deployment does not call the revocation mode.
"""
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from uuid import UUID

import deployment_identity as delivery
from release_custody import AzureCustody, CustodyError

PROJECT = "src/Niobium.Invoicing.Operations/Niobium.Invoicing.Operations.csproj"
OAUTH = "INVOICEMCPOAUTHOPTIONS__"
CLIENT_PREFIX = OAUTH + "CLIENTS__"
APP_PREFIX = "INVOICEIDENTITYOPTIONS__APPLICATIONS__"
OPTION_NAMES = {OAUTH+name for name in ("ENABLED","ISSUER","RESOURCE","SIGNINGKEY",
                                        "MAXIMUMSTARTSPERMINUTE","ACCESSTOKENLIFETIMESECONDS")}
REPORT_COUNTS = ("examined","compatible","unknownCredentialBinding","incompatible","revoked",
                 "inactive","failed")
FAILURES = {"None","StoragePermissionDenied","StorageUnavailable","InvalidFamily","Interrupted"}
OUTCOMES = {"completed","incomplete","interrupted","policy_or_release_unverified",
             "azure_login_unavailable","storage_permission_denied","storage_unavailable"}


def require(label,condition):
    delivery.require(label,condition)


def selected_account(env):
    try:
        subscription,tenant=UUID(env.get("AZURE_SUBSCRIPTION_ID","")),UUID(env.get("AZURE_TENANT_ID",""))
        require("release tenant and subscription",subscription.int and tenant.int)
        result=subprocess.run(["az","account","show","--query","{id:id,tenant:tenantId}","--output","json","--only-show-errors"],
                              capture_output=True,env=child_environment(env),timeout=60)
        require("release Azure account readback",result.returncode==0)
        selected=json.loads(result.stdout)
        require("selected release Azure account",UUID(selected["id"])==subscription and UUID(selected["tenant"])==tenant)
        return str(tenant)
    except (KeyError,TypeError,ValueError,OSError,subprocess.TimeoutExpired):
        raise SystemExit("Invalid release Azure account evidence.") from None


def health_and_discovery(stage,expected,signed=False):
    require("exact verified deployed Billee release",delivery.deployed_identity(stage)==(2,expected))
    code,metadata=delivery.public_response(stage,"/.well-known/oauth-authorization-server")
    origin="https://"+delivery.HOSTS[stage]
    require("refresh-capable OAuth discovery",code==200 and isinstance(metadata,dict) and
            metadata.get("issuer")==origin and metadata.get("token_endpoint")==origin+"/oauth/token" and
            metadata.get("revocation_endpoint")==origin+"/oauth/revoke" and
            isinstance(metadata.get("grant_types_supported"),list) and "refresh_token" in metadata["grant_types_supported"])
    methods=metadata.get("token_endpoint_auth_methods_supported")
    require("exact signed-client discovery policy", isinstance(methods,list) and
            set(methods)==({"client_secret_basic","client_secret_post","private_key_jwt"} if signed else
                           {"client_secret_basic","client_secret_post"}) and
            (metadata.get("client_id_metadata_document_supported") is True)==signed)
    if signed:
        require("reviewed signed-client algorithm", metadata.get("token_endpoint_auth_signing_alg_values_supported")==["RS256"])
    require("MCP challenge remains enabled",delivery.public_response(stage,"/mcp")[0]==401)


def verify_effective_policy(env,projected):
    # Azure's list-settings API processes the full response in Azure CLI.
    # Only names and the exact policy fields are returned to this helper.
    # Values including a possible misconfigured plaintext signing setting
    # are compared in memory, never logged or uploaded.
    expected={name.removeprefix("APPSETTING_"):value for name,value in projected.items()
              if name.removeprefix("APPSETTING_").startswith((APP_PREFIX,CLIENT_PREFIX)) or
              name.removeprefix("APPSETTING_") in OPTION_NAMES}
    def setting(name):
        return name.upper().replace(":","__")
    def selected(name):
        canonical=setting(name)
        return canonical.startswith((APP_PREFIX,CLIENT_PREFIX)) or canonical in OPTION_NAMES or canonical==delivery.FENCE.upper()
    stage,group=delivery.deployment_target(env)
    def read(query):
        result=subprocess.run(["az","functionapp","config","appsettings","list","--resource-group",group,
                               "--name",f"niobiuminvoicing-func-{stage}","--query",query,"--only-show-errors","--output","json"],
                              capture_output=True,env=child_environment(env),timeout=90)
        require("effective release OAuth settings readback",result.returncode==0)
        return json.loads(result.stdout)
    try:
        names=read("[].name")
        checked=[name for name in names if selected(name)]
        require("unambiguous effective OAuth policy",len(checked)==len(set(map(setting,checked))))
        rows=read("[?contains(`"+json.dumps(checked)+"`, name)].{name:name,value:value}")
        require("stable effective OAuth setting identity",len(rows)==len(checked) and {r["name"] for r in rows}==set(checked))
        actual={setting(r["name"]):r["value"] for r in rows}
    except (KeyError,TypeError,ValueError,OSError,subprocess.TimeoutExpired):
        raise SystemExit("Invalid effective release policy evidence.") from None
    # The normal runtime lifetime defaults to 300 if not projected explicitly;
    # an unexpected override is not assumed to be the same released policy.
    expected.setdefault(OAUTH+"ACCESSTOKENLIFETIMESECONDS","300")
    actual.setdefault(OAUTH+"ACCESSTOKENLIFETIMESECONDS","300")
    fence=actual.pop(delivery.FENCE.upper(),"false")
    require("open verified MCP release fence",isinstance(fence,str) and fence.lower()=="false")
    require("exact effective OAuth policy and groups",actual==expected)
    return int(actual[OAUTH+"ACCESSTOKENLIFETIMESECONDS"])


def prepare_policy(env):
    stage,_=delivery.deployment_target(env)
    expected_commit=env.get("SourceRevisionId","")
    require("exact current release revision",re.fullmatch("[a-f0-9]{40}",expected_commit))
    require("current Billee/private persistence ABI",delivery.reviewed_version(env)==2)
    require("interactive OAuth enabled",delivery.access(env) in delivery.SCOPES)
    tenant=selected_account(env)
    # The publish step records these exact values in job-local state after
    # preparing/deploying a versioned signing reference. Never call the
    # signing-reference mutator from this read/revoke reconciliation helper.
    digest=delivery.digest(env)
    require("previously verified release client binding",digest==env.get("REVIEWED_CLIENT_DIGEST"))
    key_reference=env.get("REVIEWED_KEY_REFERENCE","")
    projected=delivery.user_settings(env)|delivery.oauth_settings(env,digest,key_reference)
    signed=delivery.signed_client_enabled(env)=="true"
    health_and_discovery(stage,expected_commit,signed)
    lifetime=verify_effective_policy(env,projected)
    prefix="APPSETTING_"+OAUTH
    groups=[value for name,value in projected.items() if name.startswith("APPSETTING_"+APP_PREFIX)]
    clients=[dict(clientId=projected[prefix+"CLIENTS__0__CLIENTID"],
                  type=projected[prefix+"CLIENTS__0__TYPE"],
                  redirectUris=[projected[prefix+"CLIENTS__0__REDIRECTURIS__0"]],
                  allowedScopes=projected[prefix+"CLIENTS__0__ALLOWEDSCOPES"],
                  clientSecretSha256=digest)]
    if signed:
        clients.append(dict(clientId=projected[prefix+"CLIENTS__1__CLIENTID"],
                            type=projected[prefix+"CLIENTS__1__TYPE"],
                            redirectUris=[projected[prefix+"CLIENTS__1__REDIRECTURIS__0"]],
                            allowedScopes=projected[prefix+"CLIENTS__1__ALLOWEDSCOPES"]))
    return dict(stage=stage,expectedCommit=expected_commit,tenantId=tenant,
                issuer=projected[prefix+"ISSUER"],resource=projected[prefix+"RESOURCE"],
                signingKey=env["MCP_OAUTH_SIGNING_KEY"],accessTokenLifetimeSeconds=lifetime,
                maximumStartsPerMinute=int(projected[prefix+"MAXIMUMSTARTSPERMINUTE"]),
                applications=groups,clients=clients)


def child_environment(env):
    allow={"PATH","HOME","USERPROFILE","AZURE_CONFIG_DIR","LANG","LC_ALL","LC_CTYPE","SYSTEMROOT",
           "SSL_CERT_FILE","REQUESTS_CA_BUNDLE","HTTP_PROXY","HTTPS_PROXY","NO_PROXY","DOTNET_ROOT","DOTNET_CLI_HOME"}
    return {name:value for name,value in env.items() if name in allow}|{"DOTNET_NOLOGO":"1","DOTNET_CLI_TELEMETRY_OPTOUT":"1"}


def sanitized_receipt(raw,stage,operation):
    try:
        require("bounded reconciliation output",0<len(raw)<=16384)
        result=json.loads(raw)
        require("reconciliation result shape",set(result)=={"status","stage","operation","report"} and
                result["status"] in OUTCOMES and result["stage"]==stage and result["operation"]==operation)
        report=result["report"]
        if report is not None:
            require("aggregate reconciliation shape",set(report)==set(REPORT_COUNTS)|{"failure","complete"} and
                    all(type(report[name]) is int and 0<=report[name]<=2**31-1 for name in REPORT_COUNTS) and
                    report["failure"] in FAILURES and type(report["complete"]) is bool and
                    report["revoked"]<=report["incompatible"] and (operation=="revoke" or report["revoked"]==0))
        if result["status"]=="completed":
            require("complete reconciliation receipt",report is not None and report["complete"] and
                    report["failed"]==0 and report["failure"]=="None" and
                    report["examined"]==sum(report[k] for k in ("compatible","unknownCredentialBinding","incompatible","inactive")))
        return result
    except (KeyError,TypeError,ValueError):
        raise SystemExit("Invalid sanitized OAuth reconciliation receipt.") from None


def receipt_coordinates(env, operation):
    source=env.get("SourceRevisionId","")
    raw_run,raw_attempt=env.get("GITHUB_RUN_ID",""),env.get("GITHUB_RUN_ATTEMPT","")
    require("exact hosted reconciliation receipt",re.fullmatch("[a-f0-9]{40}",source)
            and re.fullmatch("[1-9][0-9]{0,15}",raw_run)
            and re.fullmatch("[1-9][0-9]{0,3}",raw_attempt))
    return source,int(raw_run),int(raw_attempt),operation


def source_compatibility(env,operation):
    # This public synthetic source comparison is provenance, not an OAuth
    # grant verdict. The actual effective target policy and each stored old
    # grant/binding are the only authority for incompatible-family selection.
    names=("RECONCILE_CONTRACT_CLASSIFICATION","RECONCILE_CONTRACT_SHA256",
           "RECONCILE_CONTRACT_BASELINE","RECONCILE_CONTRACT_SOURCE")
    if operation!="revoke" and not any(env.get(name) for name in names):
        return None
    classification,digest,baseline,source=(env.get(name,"") for name in names)
    require("exact reviewed source compatibility evidence",classification in {"compatible","review_required","breaking"}
            and bool(re.fullmatch("[a-f0-9]{64}",digest))
            and bool(re.fullmatch("[a-f0-9]{40}",baseline))
            and bool(re.fullmatch("[a-f0-9]{40}",source))
            and source==env.get("SourceRevisionId") and source!=baseline)
    return dict(classification=classification,reportSha256=digest,baseline=baseline,source=source)


def require_verified_client_reconnect(env):
    # No supported current trusted workflow evidence binds the external
    # ChatGPT registration to this exact released tier/configuration and
    # proves reconnect/renewal. Server health or repository metadata cannot
    # establish it. Do not treat an operator input/env flag as proof.
    raise SystemExit("Reconnect readiness unverified; incompatible-session invalidation is unavailable and no families were modified. Use the ordinary deployment option.")


def private_intent(custody,stage,coordinates,compatibility,client_proof):
    source,run_id,attempt,operation=coordinates
    require("verified representative client evidence",isinstance(client_proof,str) and re.fullmatch("[a-f0-9]{64}",client_proof))
    intent=dict(stage=stage,operation=operation,status="intent",source=source,
                run=run_id,attempt=attempt,sourceCompatibility=compatibility,
                representativeClientProofSha256=client_proof)
    raw=(json.dumps(intent,sort_keys=True,separators=(",",":"))+"\n").encode()
    digest=hashlib.sha256(raw).hexdigest()
    name=f"oauth-reconciliation/{source}/{run_id}-{attempt}-{operation}-intent.json"
    with tempfile.TemporaryDirectory() as directory:
        path=Path(directory)/"intent.json"
        path.write_bytes(raw)
        custody.create_once(name,path,len(raw),digest,"application/json")
    return digest


def private_receipt(custody,receipt,coordinates,compatibility=None,intent_digest=None):
    source,run_id,attempt,operation=coordinates
    private=receipt if compatibility is None else receipt|{"sourceCompatibility":compatibility}
    if intent_digest is not None:
        private=private|{"intentSha256":intent_digest}
    raw=(json.dumps(private,sort_keys=True,separators=(",",":"))+"\n").encode()
    digest=hashlib.sha256(raw).hexdigest()
    # The repository is public. Customer session counts stay in the private
    # Azure custody container; Actions receives only status + provenance.
    name=f"oauth-reconciliation/{source}/{run_id}-{attempt}-{operation}.json"
    with tempfile.TemporaryDirectory() as directory:
        path=Path(directory)/"receipt.json"
        path.write_bytes(raw)
        custody.write_once(name,path,len(raw),digest,"application/json")
    public=dict(stage=receipt["stage"],operation=operation,status=receipt["status"],
                source=source,run=run_id,attempt=attempt,receiptSha256=digest)
    if compatibility is not None:
        public["sourceCompatibility"]=compatibility
    if intent_digest is not None:
        public["intentSha256"]=intent_digest
    return public


def run(env,operation):
    require("supported reconciliation operation",operation in ("inspect","revoke"))
    # Explicit manual dispatch input in the trusted workflow; no automatic
    # fallback to revoke on a routine deployment or failed compatibility check.
    require("explicit incompatible-session selection",operation!="revoke" or env.get("RECONCILE_INCOMPATIBLE_SESSIONS")=="true")
    compatibility=source_compatibility(env,operation)
    client_proof=require_verified_client_reconnect(env) if operation=="revoke" else None
    policy=prepare_policy(env)
    coordinates=receipt_coordinates(env,operation)
    intent_digest=None
    try:
        custody=AzureCustody(policy["stage"],env)
        custody.private_container()
        if operation=="revoke":
            # Require the fresh write AND independent byte readback, not
            # merely a readable private destination or a repeat of an intent.
            intent_digest=private_intent(custody,policy["stage"],coordinates,compatibility,client_proof)
    except CustodyError:
        raise SystemExit("Private reconciliation intent destination is unavailable or already reserved; no session operation started.") from None
    interrupted=False
    try:
        result=subprocess.run(["dotnet","run","--project",PROJECT,"--configuration","Release","--no-build","--no-restore","--",operation],
                              input=json.dumps(policy).encode(),env=child_environment(env),capture_output=True,timeout=660)
        receipt=sanitized_receipt(result.stdout,policy["stage"],operation)
    except (OSError,subprocess.TimeoutExpired,SystemExit):
        if operation!="revoke":
            raise SystemExit("Read-only OAuth reconciliation process did not produce a verified result.") from None
        # A timeout, malformed report, or lost acknowledgement after a
        # successful intent does not mean that no session changed.
        interrupted=True
        receipt=dict(status="interrupted",stage=policy["stage"],operation=operation,report=None)
    try:
        public=private_receipt(custody,receipt,coordinates,compatibility,intent_digest)
    except CustodyError:
        raise SystemExit("Reconciliation outcome could not be verified. A recorded revocation intent without terminal outcome is indeterminate; inspect its exact private intent and effective state before retrying.") from None
    print(json.dumps(public,separators=(",",":")))
    if interrupted:
        return 1
    # Re-read both release identity and policy to make a concurrent manual
    # change visible, including any aggregate partial revocations above.
    prepare_policy(env)
    return 0 if result.returncode==0 and receipt["status"]=="completed" else 1


if __name__=="__main__":
    if len(sys.argv)!=2:
        raise SystemExit("Expected build, inspect or revoke.")
    if sys.argv[1]=="build":
        # Keep any credentials already exported by the setup/verification
        # steps out of the compiler process.
        subprocess.run(["dotnet","build",PROJECT,"--configuration","Release","--nologo"],
                       env=child_environment(os.environ),check=True)
    else:
        raise SystemExit(run(os.environ,sys.argv[1]))
