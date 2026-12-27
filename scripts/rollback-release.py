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
import time
from enum import Enum
from zipfile import ZipFile, BadZipFile
from uuid import UUID
from urllib.parse import urlsplit

import deployment_identity as delivery
import release_custody as custody

FIELDS={"schema","environment","source","publisher","run","attempt","manifestSha256","packageSha256","packageBytes",
        "wire","privatePersistence","storageContract","oauthContract","configurationContract","itemLayout"}
APPLICATION_RECEIPT_FIELDS={"applicationContractSchema","applicationContractSha256"}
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
        require(isinstance(receipt,dict) and type(receipt.get("schema")) is int and receipt["schema"] in (1,2),
                "unknown release receipt schema")
        expected=FIELDS if receipt["schema"]==1 else FIELDS|APPLICATION_RECEIPT_FIELDS
        require(set(receipt)==expected,"release receipt fields do not match its schema")
        if receipt["schema"]==2:
            require(type(receipt["applicationContractSchema"]) is int and receipt["applicationContractSchema"]==1 and
                    isinstance(receipt["applicationContractSha256"],str) and custody.DIGESTS.fullmatch(receipt["applicationContractSha256"]),
                    "missing or unknown application release receipt contract")
        require(receipt["environment"]==selected["tier"] and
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


class ReleaseObservation(Enum):
    TARGET_READY="target_ready"
    PREDECESSOR_READY="predecessor_ready"
    UNAVAILABLE="transport_unavailable"
    NOT_READY="not_ready"
    INVALID="invalid_health"
    UNEXPECTED="unexpected_release"
    CONTRACT_MISMATCH="contract_mismatch"


def classify_release_health(status,health,target,predecessor=None):
    """A fixed category only; never copy a health response into a receipt."""
    if type(status) is not int:
        return ReleaseObservation.INVALID
    if status!=200:
        return ReleaseObservation.NOT_READY if status in (408,429,502,503,504) else ReleaseObservation.INVALID
    if not isinstance(health,dict) or not isinstance(health.get("status"),str):
        return ReleaseObservation.INVALID
    if health["status"]!="ready":
        # The current DeploymentInfo endpoint has exactly one valid 200
        # representation (ready); a different 200 body is not authoritative.
        return ReleaseObservation.INVALID
    # This operational classifier is deliberately historical predecessor only,
    # including when the active delivery helper predates the staged verifier.
    # Any present marker is unknown/held for this path, never readiness.
    canonical={"status","commit","releaseRun","releaseAttempt","releasePublisher","billeeWireVersion","privatePersistenceVersion","mcpOAuthChallengeVersion","invoiceIdAdmissionContract"}
    if any(key not in canonical and key.casefold() in {name.casefold() for name in canonical} for key in health):
        return ReleaseObservation.CONTRACT_MISMATCH
    if ("invoiceIdAdmissionContract" in health or type(getattr(target,"storageContract",None)) is not int or target.storageContract!=1
            or predecessor is not None and (type(getattr(predecessor,"storageContract",None)) is not int or predecessor.storageContract!=1)):
        return ReleaseObservation.CONTRACT_MISMATCH
    observed=tuple(health.get(key) for key in ("commit","releaseRun","releaseAttempt","releasePublisher"))
    if (not isinstance(observed[0],str) or not custody.SOURCES.fullmatch(observed[0]) or
            not isinstance(observed[3],str) or not custody.SOURCES.fullmatch(observed[3]) or
            not isinstance(observed[1],str) or not re.fullmatch(r"[1-9][0-9]{0,15}",observed[1]) or
            not isinstance(observed[2],str) or not re.fullmatch(r"[1-9][0-9]{0,3}",observed[2])):
        return ReleaseObservation.INVALID
    if observed==identity(target):
        expected=target
        category=ReleaseObservation.TARGET_READY
    elif predecessor is not None and observed==identity(predecessor):
        expected=predecessor
        category=ReleaseObservation.PREDECESSOR_READY
    else:
        return ReleaseObservation.UNEXPECTED
    values=(health.get("billeeWireVersion"),health.get("privatePersistenceVersion"),
            health.get("mcpOAuthChallengeVersion"))
    if any(type(value) is not int for value in values) or values!=(expected.wire,expected.privatePersistence,1):
        return ReleaseObservation.CONTRACT_MISMATCH
    return category


def observe_release(stage,target,predecessor=None,*,timeout=10):
    require(type(getattr(target,"storageContract",None)) is int and target.storageContract==1 and
            (predecessor is None or type(getattr(predecessor,"storageContract",None)) is int and predecessor.storageContract==1),
            "historical predecessor only; separate reviewed writer transition required")
    observed=delivery.strict_public_response(stage,"/health",timeout=timeout)
    if observed.kind is delivery.PublicResponseKind.UNAVAILABLE:
        return ReleaseObservation.UNAVAILABLE
    if observed.kind is not delivery.PublicResponseKind.HTTP:
        return ReleaseObservation.INVALID
    return classify_release_health(observed.status,observed.body,target,predecessor)


def require_observed_release(stage,manifest):
    category=observe_release(stage,manifest)
    require(category is ReleaseObservation.TARGET_READY,
            f"running package verification failed ({category.value})")


def await_restored_release(stage,target,predecessor):
    """Bound the post-deploy handoff, not the independent final verification.

    Only the exact already selected predecessor or transient unavailable/not
    ready observations can reset the target readiness streak. An unrelated
    ready package, malformed ready response or incompatible contract refuses
    immediately. The 600s deadline is a strict acceptance/admission budget;
    each admitted public observation receives the smaller remaining socket
    timeout, and any late return is rejected. urllib's socket timeout is not
    a hard whole-response duration; the existing workflow job limit remains
    the outer bound. No additional deployment, retry or setting operation.
    """
    deadline=time.monotonic()+600
    consecutive=0
    category=ReleaseObservation.UNAVAILABLE
    while (remaining:=deadline-time.monotonic())>0:
        category=observe_release(stage,target,predecessor,timeout=min(10,remaining))
        if category in (ReleaseObservation.INVALID,ReleaseObservation.UNEXPECTED,ReleaseObservation.CONTRACT_MISMATCH):
            raise custody.CustodyError(f"rollback target readiness refused ({category.value})")
        consecutive=consecutive+1 if category is ReleaseObservation.TARGET_READY else 0
        remaining=deadline-time.monotonic()
        if remaining<=0:
            break
        if consecutive>=3:
            return
        time.sleep(min(5,remaining))
    raise custody.CustodyError(f"rollback target stable readiness timed out ({category.value})")


def setting_key(name):
    return name.casefold().replace(":","__")


# Known non-sensitive effective Functions host overrides. Compare exact
# values before/after; do not report them or query unfamiliar override values.
# Full packaged host.json is independently covered by the v2 contract digest.
HOST_PREFIX="azurefunctionsjobhost__"
HOST_BOOL={
    "extensions__servicebus__autocompletemessages",
    "extensions__http__dynamicthrottlesenabled",
    "concurrency__dynamicconcurrencyenabled","concurrency__snapshotpersistenceenabled",
}
HOST_INT={"extensions__servicebus__"+name for name in
    ("prefetchcount","maxconcurrentcalls","maxconcurrentsessions","maxmessagebatchsize","minmessagebatchsize","clientretryoptions__maxretries")
}|{"extensions__http__maxconcurrentrequests","extensions__http__maxoutstandingrequests"}
HOST_TIME={"extensions__servicebus__"+name for name in
    ("maxautolockrenewalduration","maxbatchwaittime","sessionidletimeout","clientretryoptions__trytimeout",
     "clientretryoptions__delay","clientretryoptions__maxdelay")
}|{"functiontimeout"}
DISABLED_FLAG=re.compile(r"azurewebjobs([._])([a-z][a-z0-9]{0,126})\1disabled")
# The reviewed Bicep deliberately projects exactly these two equivalent
# cleanup settings. No other disabled-function alias pair is admitted.
OAUTH_CLEANUP_DISABLED_KEYS=frozenset({
    "azurewebjobs.invoicemcpoauthcleanup.disabled",
    "azurewebjobs_invoicemcpoauthcleanup_disabled",
})
QUEUE_SETTING_KINDS={
    "fullyqualifiednamespace":"namespace","credential":"managedidentity","clientid":"guid",
    "usewebsocket":"bool","enableinteractiveidentity":"bool","maxretries":"int",
    "maxdelay":"time","connectionidletimeout":"time",
}
QUEUE_PREFIXES=("notificationqueueoptions__","servicebusoptions__","azurewebjobsservicebus__")
def queue_setting_kind(key):
    prefix=next((p for p in QUEUE_PREFIXES if key.startswith(p)),None)
    return QUEUE_SETTING_KINDS.get(key[len(prefix):]) if prefix else None
def host_override_kind(key):
    if not key.startswith(HOST_PREFIX):
        return None
    suffix=key[len(HOST_PREFIX):]
    if suffix in HOST_BOOL:return "bool"
    if suffix in HOST_INT:return "int"
    if suffix in HOST_TIME:return "time"
    if suffix=="extensions__http__routeprefix":return "route"
    if suffix=="extensions__servicebus__clientretryoptions__mode":return "retry"
    if re.fullmatch(r"logging__loglevel__[a-z0-9_.-]{1,128}",suffix):return "log"
    return None


def supported_host_value(kind,value):
    if not isinstance(value,str) or len(value)>256:return False
    if kind=="bool":return value.casefold() in ("true","false")
    if kind=="int":return re.fullmatch(r"-?[0-9]{1,10}",value) is not None and -1<=int(value)<=2147483647
    if kind=="time":return re.fullmatch(r"(?:-1|(?:[0-9]{1,3}\.)?[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?)",value) is not None
    if kind=="route":return re.fullmatch(r"[A-Za-z0-9_/-]{0,128}",value) is not None
    if kind=="retry":return value.casefold() in ("fixed","exponential")
    if kind=="log":return value.casefold() in ("trace","debug","information","warning","error","critical","none")
    if kind=="namespace":return re.fullmatch(r"[a-z0-9][a-z0-9-]{0,62}\.servicebus\.windows\.net",value,re.IGNORECASE) is not None
    if kind=="managedidentity":return value.casefold()=="managedidentity"
    if kind=="guid":
        try:return UUID(value).int!=0
        except ValueError:return False
    return False


def exact_scope_words(value):
    words=value.split(" ")
    allowed={delivery.READ,"invoicing.mcp.draft","invoicing.mcp.directory","invoicing.mcp.billees","invoicing.mcp.issue"}
    require(delivery.READ in words and set(words)<=allowed and len(words)==len(set(words)),"unsupported current OAuth grant registry")
    return set(words)


def configured_clients(selected,stage,enabled):
    prefix="invoicemcpoauthoptions__clients__"
    entries={key[len(prefix):]:value for key,value in selected.items() if key.startswith(prefix)}
    static_fields={"0__clientid","0__type","0__redirecturis__0","0__allowedscopes","0__clientsecretsha256"}
    signed_fields={"1__clientid","1__type","1__redirecturis__0","1__allowedscopes"}
    if not enabled:
        require(not entries,"disabled OAuth has a stale client registry")
        return False,set()
    require(set(entries) in (static_fields,static_fields|signed_fields),"unknown or incomplete current OAuth client registry")
    require(entries["0__type"]=="Confidential" and bool(entries["0__clientid"]) and
            re.fullmatch(r"[a-f0-9]{64}",entries["0__clientsecretsha256"]),"invalid static OAuth registration")
    callback=urlsplit(entries["0__redirecturis__0"])
    require(callback.scheme=="https" and callback.hostname and callback.username is None and callback.password is None and
            not callback.fragment,"invalid configured static OAuth redirect")
    scopes=exact_scope_words(entries["0__allowedscopes"])
    signed=set(entries)==static_fields|signed_fields
    if signed:
        require(stage=="test" and entries["1__type"]=="ChatGptClientMetadataDocument" and
                entries["1__clientid"]==delivery.SIGNED_CLIENT and entries["1__redirecturis__0"]==delivery.SIGNED_CALLBACK and
                entries["1__allowedscopes"]==delivery.READ and entries["0__clientid"]!=entries["1__clientid"],
                "unsupported current signed OAuth registration")
    return signed,scopes


def exact_list(value,expected):
    return isinstance(value,list) and all(isinstance(item,str) for item in value) and len(value)==len(expected) and set(value)==set(expected)


def compatible_configuration(env,current,target):
    # Offline custody understands ABI2, but this operational helper is the
    # historical predecessor only until an independently reviewed transition
    # establishes authenticated current retained native receipt and PE.
    require(current.storageContract==1 and target.storageContract==1,
            "historical predecessor only; separate reviewed writer transition required")
    # The preparation can be installed with the old active custody helper:
    # legacy receipts remain inspectable but cannot establish an application
    # or queue contract, so neither checking nor deploying is permitted.
    application_compatible=getattr(custody,"application_compatible",None)
    require(callable(application_compatible) and application_compatible(current,target),
            "missing or incompatible application/queue release contract; use reviewed roll-forward")
    require(custody.compatible(current,target),"incompatible wire, storage, OAuth, configuration ABI or write layout; use reviewed roll-forward")
    require(current.wire==2 and current.privatePersistence==1 and
            current.storageContract in getattr(custody,"SUPPORTED_STORAGE_CONTRACTS",(custody.STORAGE_CONTRACT,)) and current.oauthContract==custody.OAUTH_CONTRACT and
            current.configurationContract==custody.CONFIGURATION_CONTRACT,
            "rollback helper does not understand the running release compatibility contract")
    stage=current.environment
    require_observed_release(stage,current)
    delivery.verify_release_item_layout(env,current)
    writer_verifier = getattr(delivery,"verify_running_writer_contract",None)
    if callable(writer_verifier):
        writer_verifier(stage,current)
    # Compare exact applicable settings, not raw keys or arbitrary unrelated
    # configuration. Azure CLI receives the app settings before projection;
    # the helper neither logs nor publishes the projected values.
    names=json.loads(delivery.app_settings_command(env,"list","--query","[].name","--output","json"))
    require(isinstance(names,list) and all(isinstance(name,str) for name in names),"invalid app setting inventory")
    fixed={
        delivery.FENCE.casefold(),"azurewebjobs_invoicemcp_disabled",delivery.OAUTH_ENABLED.casefold(),delivery.TOKEN_TTL.casefold(),
        "billingoptions__usebillerscopeditemsfornewinvoices","invoicemcpoauthoptions__issuer",
        "invoicemcpoauthoptions__resource","invoicemcpoauthoptions__maximumstartsperminute",
        "invoicemcpoauthoptions__signingkey","invoicemcpoauthoptions__cleanupenabled",
        "azurewebjobs.invoicemcpoauthcleanup.disabled","azurewebjobs_invoicemcpoauthcleanup_disabled",
        "invoiceidentityoptions__exchangeresource","identityserviceoptions__accesstokenendpoint",
        "identityserviceoptions__accesstokenissuer","identityserviceoptions__accesstokenaudience",
        "identityserviceoptions__idtokenissuer","profileoptions__profileservicehost",
        "functions_worker_runtime","functions_extension_version","functions_worker_runtime_version",
    }
    pattern=re.compile(r"invoicemcpoauthoptions__clients__[0-9]+__(clientid|type|redirecturis__[0-9]+|allowedscopes|clientsecretsha256)"
                       r"|invoiceidentityoptions__applications__[0-9]+|identityserviceoptions__tokenexchangeclientids__[0-9]+")
    keys={}
    host_keys={}
    queue_keys={}
    disabled_flags={}
    for name in names:
        key=setting_key(name)
        canonical=key.removeprefix("kv_")
        disabled=DISABLED_FLAG.fullmatch(canonical)
        if disabled:
            function=disabled.group(2)
            require(key==canonical and key not in keys,
                    "ambiguous current function-disabled setting aliases")
            aliases=disabled_flags.setdefault(function,set())
            require(not aliases or (function=="invoicemcpoauthcleanup" and
                    (aliases|{key})==OAUTH_CLEANUP_DISABLED_KEYS),
                    "ambiguous current function-disabled setting aliases")
            keys[key]=name
            aliases.add(key)
        elif canonical.startswith("azurewebjobs") and canonical.endswith("disabled"):
            raise custody.CustodyError("unclassified current function-disabled setting spelling")
        elif canonical.startswith("azurefunctionsjobhost"):
            kind=host_override_kind(canonical)
            require(key==canonical and key not in keys and kind is not None,
                    "unrecognized or ambiguous current Functions host override")
            keys[key]=name
            host_keys[key]=kind
        elif canonical=="azurewebjobsservicebus" or canonical.startswith(QUEUE_PREFIXES):
            kind=queue_setting_kind(canonical)
            # A bare connection string or Keys configuration is never read
            # or emitted by this compatibility check.
            require(key==canonical and key not in keys and kind is not None,
                    "unclassified effective queue connection configuration")
            keys[key]=name
            queue_keys[key]=kind
        elif canonical in fixed or pattern.fullmatch(canonical):
            require(key==canonical and key not in keys,"ambiguous current OAuth, identity or item setting aliases")
            keys[key]=name
        elif canonical.startswith(("invoicemcpoauthoptions__","invoiceidentityoptions__","invoiceidentitybindingoptions__")):
            raise custody.CustodyError("unrecognized current OAuth or identity configuration")
    require(disabled_flags.get("invoicemcpoauthcleanup",set())==OAUTH_CLEANUP_DISABLED_KEYS,
            "missing reviewed OAuth cleanup disabled-setting pair")
    allowed=list(keys.values())
    query="[?contains(`"+json.dumps(allowed)+"`, name)].{name:name,value:value}"
    rows=json.loads(delivery.app_settings_command(env,"list","--query",query,"--output","json"))
    require(isinstance(rows,list) and len(rows)==len(allowed) and
            all(isinstance(row,dict) and row.get("name") in allowed and isinstance(row.get("value"),str) for row in rows),
            "incomplete rollback compatibility settings")
    selected={setting_key(row["name"]):row["value"] for row in rows}
    require(set(selected)==set(keys),"ambiguous rollback compatibility values")
    require(all(supported_host_value(kind,selected[key]) for key,kind in host_keys.items()) and
            all(supported_host_value("bool",selected[key]) for aliases in disabled_flags.values() for key in aliases) and
            all(supported_host_value(kind,selected[key]) for key,kind in queue_keys.items()),
            "invalid effective Functions host, queue connection or disabled-function setting")
    # Both exact reviewed cleanup spellings must mean the same thing and agree
    # with the explicit application cleanup flag. The complete selected map,
    # including both raw values, is still compared before and after restoration.
    cleanup_enabled=selected.get("invoicemcpoauthoptions__cleanupenabled","").casefold()
    require(cleanup_enabled in ("true","false") and
            all(selected[key].casefold()==("false" if cleanup_enabled=="true" else "true")
                for key in OAUTH_CLEANUP_DISABLED_KEYS),
            "conflicting or invalid reviewed OAuth cleanup disabled-setting pair")
    mcp_disabled=any(selected[key].casefold()!="false" for key in disabled_flags.get("invoicemcp",()))
    require(selected.get(delivery.FENCE.casefold(),"false").lower()=="false" and not mcp_disabled,
            "current MCP cutover fence is not open")
    enabled=selected.get(delivery.OAUTH_ENABLED.casefold(),"").lower()
    require(enabled in ("true","false"),"unknown current OAuth configuration")
    require(enabled!="true" or cleanup_enabled=="true","enabled OAuth requires enabled transaction cleanup")
    signed,scopes=configured_clients(selected,stage,enabled=="true")
    status,metadata=delivery.public_response(stage,"/.well-known/oauth-authorization-server")
    resource_status,resource=delivery.public_response(stage,"/.well-known/oauth-protected-resource/mcp")
    if enabled=="true":
        issuer="https://"+delivery.HOSTS[stage]
        reference=selected.get("invoicemcpoauthoptions__signingkey","")
        require(selected.get("invoicemcpoauthoptions__issuer")==issuer and
                selected.get("invoicemcpoauthoptions__resource")==issuer+"/mcp" and
                re.fullmatch(rf"@Microsoft\.KeyVault\(SecretUri=https://niobiuminvoicing-kv-{stage}\.vault\.azure\.net/secrets/{delivery.KEY_NAME}/[a-fA-F0-9]{{32}}\)",reference,re.IGNORECASE),
                "current issuer, resource or versioned signing-key reference does not match the reviewed tier")
        methods={"client_secret_basic","client_secret_post"}|({"private_key_jwt"} if signed else set())
        signed_fields={"client_id_metadata_document_supported","token_endpoint_auth_signing_alg_values_supported","revocation_endpoint_auth_signing_alg_values_supported"}
        require(status==200 and isinstance(metadata,dict) and metadata.get("issuer")==issuer and
                metadata.get("authorization_endpoint")==issuer+"/oauth/authorize" and
                metadata.get("token_endpoint")==issuer+"/oauth/token" and
                metadata.get("revocation_endpoint")==issuer+"/oauth/revoke" and
                exact_list(metadata.get("response_types_supported"),["code"]) and
                exact_list(metadata.get("grant_types_supported"),["authorization_code","refresh_token"]) and
                exact_list(metadata.get("code_challenge_methods_supported"),["S256"]) and
                exact_list(metadata.get("token_endpoint_auth_methods_supported"),methods) and
                exact_list(metadata.get("revocation_endpoint_auth_methods_supported"),methods) and
                exact_list(metadata.get("scopes_supported"),scopes) and
                metadata.get("authorization_response_iss_parameter_supported") is True,
                "current public authentication mode incompatible with this rollback helper")
        require((signed and metadata.get("client_id_metadata_document_supported") is True and
                 metadata.get("token_endpoint_auth_signing_alg_values_supported")==["RS256"] and
                 metadata.get("revocation_endpoint_auth_signing_alg_values_supported")==["RS256"]) or
                (not signed and not signed_fields.intersection(metadata)),"current signed-client metadata differs from exact configured registry")
        require(resource_status==200 and isinstance(resource,dict) and resource.get("resource")==issuer+"/mcp" and
                resource.get("authorization_servers")==[issuer] and resource.get("bearer_methods_supported")==["header"] and
                exact_list(resource.get("scopes_supported"),scopes),"current protected resource differs from authorization registry")
        # Compare stable metadata after sorting only validated string arrays.
        for key,value in (("__authorization_metadata__",metadata),("__protected_resource_metadata__",resource)):
            selected[key]=json.dumps({name:sorted(item) if isinstance(item,list) else item
                                      for name,item in value.items()},sort_keys=True,separators=(",",":"))
    else:
        require(status==404 and resource_status==404,"disabled OAuth discovery does not match current settings")
    selected["__signed_client__"]=signed
    return selected


def run_rollback_azd(env,args,step):
    # The selected step names are fixed constants. Never emit raw Azure/AZD
    # output, request tokens, environment contents or exception arguments.
    try:
        subprocess.run(args,check=True,env=env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    except subprocess.CalledProcessError as error:
        raise custody.CustodyError(f"rollback AZD {step} failed (exit {error.returncode})") from None
    except OSError:
        raise custody.CustodyError(f"rollback AZD {step} could not start") from None


def deploy_exact(env,stage,path,manifest,predecessor,expected_configuration):
    require(type(manifest.storageContract) is int and manifest.storageContract==1 and
            type(predecessor.storageContract) is int and predecessor.storageContract==1,
            "historical predecessor only; separate reviewed writer transition required")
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
    # The existing GitHub-federated AZD login recreates its credential in
    # each CLI process. No new identity, grant or application credential.
    require(all(isinstance(env.get(name),str) and env[name].strip() for name in
                ("ACTIONS_ID_TOKEN_REQUEST_TOKEN","ACTIONS_ID_TOKEN_REQUEST_URL")),
            "reviewed hosted AZD OIDC request context is unavailable")
    require_observed_release(stage,predecessor)
    # AZD local environment only. No provision, up, package, app setting
    # mutation, backup, or historical workflow execution is performed.
    run_rollback_azd(env,["azd","env","new",stage,"--subscription",subscription,"--location",location,"--no-prompt"],"environment creation")
    run_rollback_azd(env,["azd","env","set","AZURE_RESOURCE_GROUP",group,"--environment",stage,"--no-prompt"],"resource group binding")
    manifest.verify_file(path)
    require(compatible_configuration(env,predecessor,manifest)==expected_configuration,
            "relevant historical package or configuration changed before rollback deployment")
    require_observed_release(stage,predecessor)
    run_rollback_azd(env,["azd","deploy","niobiuminvoicing","--from-package",str(path),"--environment",stage,"--no-prompt"],"package deployment")
    manifest.verify_file(path)
    try:
        await_restored_release(stage,manifest,predecessor)
    except (SystemExit,OSError,TypeError,ValueError,KeyError,AttributeError):
        raise custody.CustodyError("rollback deployed package identity could not be verified") from None


def main(env,current_archive,target_archive,report,force_check):
    result={"status":"unverified","environment":None,"phase":"selection"}
    try:
        selected=selection(env)
        stage,action=selected["tier"],"check" if force_check else selected["action"]
        require(env.get("AZURE_RESOURCE_GROUP")==f"rg-niobium-invoicing-{stage}" and
                env.get("CUSTOM_DOMAIN_NAME",delivery.HOSTS[stage])==delivery.HOSTS[stage],"wrong reviewed rollback target")
        env=dict(env)|{"CUSTOM_DOMAIN_NAME":delivery.HOSTS[stage]}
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
        result["signedClient"]=before.get("__signed_client__",False)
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
            require(compatible_configuration(env,current,target)==before,"relevant current package or configuration changed during custody verification")
            if action=="check":
                result["status"]="compatible_verified_check"
            elif same:
                result["status"]="already_running"
            else:
                result["phase"]="deployment"
                deploy_exact(env,stage,downloaded,target,current,before)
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
