"""Independently verify and optionally restore an exact previously accepted package.

Only the manually selected reviewed workflow invokes this. No provisioning,
settings writes, secret rotation, package publication or session revocation.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import stat
import tempfile
from zipfile import ZipFile, BadZipFile
from uuid import UUID

import deployment_identity as delivery
import release_custody as custody

FIELDS={"schema","environment","source","publisher","run","attempt","manifestSha256","packageSha256","packageBytes",
        "wire","privatePersistence","storageContract","oauthContract","configurationContract","itemLayout"}
SELECTED={"tier","source","publisher","run","attempt","artifact","digest"}
SELECTION={"tier","action","current","target"}


def require(ok, label):
    if not ok:
        raise custody.CustodyError(label)


def json_bytes(data):
    def unique(pairs):
        result={}
        for key,value in pairs:
            require(key not in result,"duplicate release evidence field")
            result[key]=value
        return result
    return json.loads(data,object_pairs_hook=unique)


def selection(env):
    try:
        target=json_bytes(env["ROLLBACK_SELECTION"])
        require(isinstance(target,dict) and set(target)==SELECTION and target["tier"] in ("test","prod") and
                target["action"] in ("check","rollback"),"invalid reviewed rollback selection")
        for key in ("current","target"):
            item=target[key]
            require(isinstance(item,dict) and set(item)==SELECTED and item["tier"]==target["tier"] and
                    all(isinstance(item[name],str) and custody.SOURCES.fullmatch(item[name]) for name in ("source","publisher")) and
                    all(type(item[name]) is int and 0<item[name]<2**53 for name in ("run","attempt","artifact")) and
                    isinstance(item["digest"],str) and custody.DIGESTS.fullmatch(item["digest"]),"invalid release receipt coordinates")
        require(env["AZURE_ENV_NAME"]==target["tier"] and env.get("GITHUB_REF")=="refs/heads/main" and
                env.get("GITHUB_ACTIONS")=="true","wrong hosted rollback environment")
        return target
    except (TypeError,ValueError,KeyError):
        raise custody.CustodyError("invalid reviewed rollback selection") from None


def read_receipt(path, selected):
    require(path.is_file() and not path.is_symlink() and 0<path.stat().st_size<=65536 and
            custody.sha_file(path)==selected["digest"],"downloaded digest receipt archive differs from GitHub")
    try:
        with ZipFile(path) as archive:
            entries=archive.infolist()
            require(len(entries)==1 and entries[0].filename=="release-package-receipt.json" and
                    0<entries[0].file_size<=8192 and not entries[0].flag_bits&1 and
                    not stat.S_ISLNK(entries[0].external_attr>>16),"invalid digest receipt archive")
            receipt=json_bytes(archive.read(entries[0]))
        require(isinstance(receipt,dict) and set(receipt)==FIELDS and type(receipt["schema"]) is int and
                receipt["schema"]==custody.SCHEMA and receipt["environment"]==selected["tier"] and
                all(receipt[key]==selected[key] for key in ("source","publisher","run","attempt")) and
                all(type(receipt[key]) is int for key in ("run","attempt","packageBytes","wire","privatePersistence",
                    "storageContract","oauthContract","configurationContract")) and
                all(isinstance(receipt[x],str) and custody.DIGESTS.fullmatch(receipt[x]) for x in ("manifestSha256","packageSha256")),
                "receipt differs from exact selected original workflow")
        return receipt
    except custody.CustodyError:
        raise
    except (OSError,ValueError,TypeError,KeyError,BadZipFile,RuntimeError):
        raise custody.CustodyError("invalid digest receipt archive") from None


def manifest_from(private, receipt):
    result=private.load_manifest(receipt["source"],receipt["run"],receipt["attempt"],receipt["manifestSha256"])
    require(custody.sanitized_receipt(result)==receipt,"private manifest differs from the authenticated public receipt")
    return result


def identity(manifest):
    return (manifest.source,str(manifest.run),str(manifest.attempt),manifest.publisher)


def compatible_configuration(env,current,target):
    require(custody.compatible(current,target),"incompatible wire, storage, OAuth, configuration ABI or write layout; use reviewed roll-forward")
    require(current.wire==2 and current.privatePersistence==1 and
            current.storageContract==custody.STORAGE_CONTRACT and current.oauthContract==custody.OAUTH_CONTRACT and
            current.configurationContract==custody.CONFIGURATION_CONTRACT,
            "rollback helper does not understand the running release compatibility contract")
    stage=current.environment
    require(delivery.observed_package_identity(stage)==identity(current),"running package changed after selection")
    delivery.verify_release_item_layout(env,current)
    # Ensure no active cutover fence or new authentication mode is silently
    # reinterpreted by older code. Do not read business rows or print settings.
    names=json.loads(delivery.app_settings_command(env,"list","--query","[].name","--output","json"))
    require(isinstance(names,list) and all(isinstance(name,str) for name in names),"invalid app setting inventory")
    allowed=[name for name in names if name.casefold() in {
        delivery.FENCE.casefold(),delivery.OAUTH_ENABLED.casefold(),delivery.TOKEN_TTL.casefold(),
        "billingoptions__usebillerscopeditemsfornewinvoices","invoicemcpoauthoptions__issuer",
        "invoicemcpoauthoptions__resource","invoicemcpoauthoptions__maximumstartsperminute",
    } or re.fullmatch(r"invoicemcpoauthoptions__clients__[0-9]+__(clientid|type|redirecturis__[0-9]+|allowedscopes|clientsecretsha256)",
                       name.casefold()) or re.fullmatch(r"invoiceidentityoptions__applications__[0-9]+",name.casefold())]
    require(len({name.casefold() for name in allowed})==len(allowed),"ambiguous current OAuth or item settings")
    query="[?contains(`"+json.dumps(allowed)+"`, name)].{name:name,value:value}"
    rows=json.loads(delivery.app_settings_command(env,"list","--query",query,"--output","json"))
    require(isinstance(rows,list) and len(rows)==len(allowed),"incomplete rollback compatibility settings")
    selected={row["name"].casefold():row["value"] for row in rows}
    require(len(selected)==len(allowed) and all(isinstance(v,str) for v in selected.values()),
            "ambiguous rollback compatibility values")
    require(selected.get(delivery.FENCE.casefold(),"false").lower()=="false","current MCP cutover fence is not open")
    enabled=selected.get(delivery.OAUTH_ENABLED.casefold(),"").lower()
    require(enabled in ("true","false"),"unknown current OAuth configuration")
    status,metadata=delivery.public_response(stage,"/.well-known/oauth-authorization-server")
    if enabled=="true":
        issuer="https://"+delivery.HOSTS[stage]
        require(status==200 and isinstance(metadata,dict) and metadata.get("issuer")==issuer and
                metadata.get("token_endpoint")==issuer+"/oauth/token" and
                not metadata.get("client_id_metadata_document_supported",False) and
                isinstance(metadata.get("token_endpoint_auth_methods_supported"),list) and
                bool(metadata["token_endpoint_auth_methods_supported"]) and
                set(metadata["token_endpoint_auth_methods_supported"])<={"none","client_secret_basic","client_secret_post"} and
                metadata.get("authorization_response_iss_parameter_supported") is True,
                "current authentication mode incompatible with this rollback helper")
        # Compare actual stable metadata too. Sorting lists avoids reporting
        # harmless serialization order as a configuration change.
        selected["__authorization_metadata__"]=json.dumps({
            key:sorted(value) if isinstance(value,list) else value
            for key,value in metadata.items()
        },sort_keys=True,separators=(",",":"))
    else:
        require(status==404,"disabled OAuth discovery does not match the current settings")
    return selected


def deploy_exact(env,stage,path,manifest):
    require(env.get("GITHUB_ACTIONS")=="true" and env.get("GITHUB_REF")=="refs/heads/main",
            "rollback deployment is restricted to reviewed hosted CI")
    group=f"rg-niobium-invoicing-{stage}"
    require(env.get("AZURE_RESOURCE_GROUP")==group,"wrong rollback resource group")
    try:
        subscription=str(UUID(env["AZURE_SUBSCRIPTION_ID"]))
    except (KeyError,ValueError):
        raise custody.CustodyError("invalid rollback subscription") from None
    location=env.get("AZURE_LOCATION","")
    require(re.fullmatch(r"[a-z0-9]+",location),"invalid rollback Azure location")
    # AZD local environment only. No provision, up, package, app setting
    # mutation, backup, or historical workflow execution is performed.
    subprocess.run(["azd","env","new",stage,"--subscription",subscription,"--location",location,"--no-prompt"],
                   check=True,env=env)
    subprocess.run(["azd","env","set","AZURE_RESOURCE_GROUP",group,"--environment",stage,"--no-prompt"],
                   check=True,env=env)
    manifest.verify_file(path)
    subprocess.run(["azd","deploy","niobiuminvoicing","--from-package",str(path),"--environment",stage,"--no-prompt"],
                   check=True,env=env)
    manifest.verify_file(path)
    delivery.await_evidence(lambda: delivery.observed_package_identity(stage)==identity(manifest),
                            "exact rollback package identity",seconds=600)


def main(env,current_archive,target_archive,report,force_check):
    result={"status":"unverified","environment":None,"phase":"selection"}
    try:
        selected=selection(env)
        stage,action=selected["tier"],"check" if force_check else selected["action"]
        result.update(environment=stage,action=action)
        result["phase"]="private_manifests"
        private=custody.AzureCustody(stage,env)
        current=manifest_from(private,read_receipt(current_archive,selected["current"]))
        target=manifest_from(private,read_receipt(target_archive,selected["target"]))
        result.update(current=current.source,target=target.source,currentRun=current.run,currentAttempt=current.attempt,
                      targetRun=target.run,targetAttempt=target.attempt,packageSha256=target.sha256)
        result["phase"]="current_compatibility"
        before=compatible_configuration(env,current,target)
        result["compatible"]=True
        result["phase"]="package_bytes"
        with tempfile.TemporaryDirectory(prefix="verified-rollback-",dir=env["RUNNER_TEMP"]) as root:
            downloaded=Path(root)/"target.zip"
            private.restore_bytes(target,downloaded)
            same=identity(current)==identity(target) and current.sha256==target.sha256
            if not same:
                # The presently running package remains eligible for deliberate
                # restoration only if its own retained bytes prove exact.
                private.restore_bytes(current,Path(root)/"current.zip")
            result["packageBytesVerified"]=True
            require(delivery.observed_package_identity(stage)==identity(current),"running package changed during custody verification")
            if action=="check":
                result["status"]="compatible_verified_check"
            elif same:
                result["status"]="already_running"
            else:
                result["phase"]="deployment"
                deploy_exact(env,stage,downloaded,target)
                result["status"]="package_deployed"
            if action=="rollback":
                result["phase"]="restored_identity_and_configuration"
                after=compatible_configuration(env,target,target)
                require(after==before,"relevant current configuration changed during rollback")
                result["verifiedHealth"]=True
                # Caller must still prove the representative TEST/PROD
                # acceptance checks; health and bytes alone are insufficient.
                result["acceptance"]="required"
        result["phase"]="complete"
        return 0
    except custody.CustodyError as error:
        result["status"]="unverified"
        result["reason"]=str(error)
        return 1
    except (SystemExit,subprocess.CalledProcessError,OSError,TypeError,ValueError,KeyError,AttributeError):
        result["status"]="unverified"
        result["reason"]="release selection, configuration or deployment could not be verified; inspect reviewed workflow"
        return 1
    finally:
        report.parent.mkdir(parents=True,exist_ok=True)
        report.write_text(json.dumps(result,sort_keys=True,separators=(",",":"))+"\n")
        print(json.dumps(result,sort_keys=True,separators=(",",":")))


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--current-receipt",required=True,type=Path)
    parser.add_argument("--target-receipt",required=True,type=Path)
    parser.add_argument("--report",required=True,type=Path)
    parser.add_argument("--check-only",action="store_true")
    args=parser.parse_args()
    raise SystemExit(main(os.environ,args.current_receipt,args.target_receipt,args.report,args.check_only))
