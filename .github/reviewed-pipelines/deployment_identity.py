"""Project registered applications and optional MCP client policy, never individual billers."""
import base64
from contextlib import contextmanager
from enum import Enum
import errno
import http.client
import hashlib
import json
import os
import re
import selectors
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from urllib.parse import urlsplit
from urllib import request, error
from typing import NamedTuple
from uuid import UUID

if __name__ != "_bound_release_compiler":
    from release_custody import AzureCustody, create_manifest, write_receipt

HOSTS = {"test": "test.api.invoicing.niobium.co.nz", "prod": "api.invoicing.niobium.co.nz"}
READ = "invoicing.mcp.read"
SCOPES = {"read": READ, "read-draft": READ + " invoicing.mcp.draft"}
WORKFLOW_PERMISSIONS = ("directory", "customers", "billees", "issue")
WORKFLOW_SETTING = "MCP_OAUTH_WORKFLOW_PERMISSIONS"
KEY_NAME = "INVOICEMCPOAUTHOPTIONS--SIGNINGKEY"
SIGNED_SETTING = "MCP_OAUTH_TEST_SIGNED_CHATGPT"
SIGNED_CLIENT = "https://chatgpt.com/oauth/client.json"
SIGNED_CALLBACK = "https://chatgpt.com/connector_platform_oauth_redirect"
LAYOUT_AZD_SHA256 = "47280b59b6d3b34436f42b426ab1001e65244cca216be3f48248fba2013310ce"
LAYOUT_COMPILER_SHA256 = "34ed5bae619f0f3ed2a131ea8b297a4a7236ca848ff31118a36732b52885a01f"
LAYOUT_APP_PROJECTION_SHA256 = "55488c081d9714e4c6493bc857515e93892eb63466cb6b9540539377b60906db"
LAYOUT_SITE_PROJECTION_SHA256 = "293af5c3333fa5c9ac38efc859f867aeb44b04b8df090b5ffd3e93b3fa2ca163"
LAYOUT_CONTRIBUTOR_SHA256 = {
    "notificationFailureSettings": "d1cb85304ab323ca42ff5d7580c502fae9580091acf9bf2199c394a5527f8a47",
    "testRecipientLinkSettings": "441bfc5fbb661725a0f8c7813afe80de7a599fa283b354c90715fa2223b1d92a",
    "publicBillingEndpointSettings": "244ac3bc430f248ab5a2f37bf297591425a8cf6566521f118997ef26ba9cdcdd",
    "invoiceMcpOAuthSettings": "b609cee5ee875993099f03a991d76a6c086d25b2141a396b32bf8b01b212079b",
    "profileSettings": "a733659d588420efed09a8458ea559f2244b89e1d229dc901b7f9e90fb1d660d",
}
LAYOUT_MODULE_SNAPSHOT_SHA256 = "313b8915f08d5f9bfd55b3788fb97bae994d2d4a55ad3c37d0f5ffb798ff5153"
LAYOUT_PUBLIC_MODULES = [
    "bicep$avm$res$insights$component/0.7.2$",
    "bicep$avm$res$key-vault$vault/0.14.0$",
    "bicep$avm$res$managed-identity$user-assigned-identity/0.6.0$",
    "bicep$avm$res$operational-insights$workspace/0.15.1$",
    "bicep$avm$res$storage$storage-account/0.32.0$",
    "bicep$avm$res$web$serverfarm/0.7.0$",
    "bicep$avm$res$web$site/0.24.0$"
]
LAYOUT_AZD_ROOT = Path(".azure")
ITEM_LAYOUT_BINDING = Path("infra/.reviewed-item-layout")
ITEM_LAYOUT_INPUT = "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES"
ITEM_LAYOUT_SETTING = "BillingOptions__UseBillerScopedItemsForNewInvoices"


def require(name, valid):
    if not valid:
        raise SystemExit("Missing or invalid " + name + ".")


def access(env):
    mode = env.get("MCP_OAUTH_ACCESS") or "disabled"
    require("MCP_OAUTH_ACCESS", mode == "disabled" or mode in SCOPES)
    return mode


def manifest_version(path=Path("config/mcp-wire-version.json")):
    if not path.exists():
        return 1
    require("MCP wire manifest", path.is_file() and not path.is_symlink() and path.stat().st_size <= 128)
    try:
        value = json.loads(path.read_bytes())
    except (ValueError, OSError):
        raise SystemExit("Invalid MCP wire manifest.") from None
    require("MCP wire manifest", type(value) is dict and set(value) == {"billeeWireVersion", "privatePersistenceVersion"}
            and type(value["billeeWireVersion"]) is int and value["billeeWireVersion"] == 2
            and type(value["privatePersistenceVersion"]) is int and value["privatePersistenceVersion"] == 1)
    return 2


def reviewed_version(env, *, publishing=False):
    stage, _ = deployment_target(env)
    if stage == "prod":
        return manifest_version()
    raw = env.get("REVIEWED_MCP_WIRE_VERSION")
    require("reviewed MCP wire version", raw in ("1", "2"))
    version = int(raw)
    if publishing:
        require("candidate MCP wire manifest", manifest_version() == version)
    return version


def workflow_permissions(env):
    """Canonicalize the separately opted-in scopes; never infer them from a base mode."""
    raw = env.get(WORKFLOW_SETTING, "")
    if raw == "":
        return ""
    values = raw.split(",")
    version = reviewed_version(env)
    require(WORKFLOW_SETTING, access(env) in SCOPES and len(values) == len(set(values))
            and all(value in WORKFLOW_PERMISSIONS for value in values)
            and ("billees" if version == 1 else "customers") not in values)
    return ",".join(value for value in WORKFLOW_PERMISSIONS if value in values)


def signed_client_enabled(env):
    """Explicit TEST-only compatible additional client; never infer it from the static credential."""
    raw = env.get(SIGNED_SETTING, "") or "false"
    require(SIGNED_SETTING, raw in ("false", "true"))
    if raw == "true":
        require("isolated signed ChatGPT TEST registration", env.get("AZURE_ENV_NAME") == "test"
                and access(env) in SCOPES and reviewed_version(env) == 2)
    return raw


def user_settings(env):
    stage = env["AZURE_ENV_NAME"]
    require("CUSTOM_DOMAIN_NAME", stage in HOSTS and env["CUSTOM_DOMAIN_NAME"] == HOSTS[stage])
    mode = access(env)
    workflow_permissions(env)
    signed_client_enabled(env)
    settings = {"APPSETTING_BILLINGOPTIONS__GETINVOICEENDPOINT": "https://" + HOSTS[stage]}
    client, resource = env.get("IDENTITY_EXCHANGE_CLIENT_ID", ""), env.get("IDENTITY_EXCHANGE_RESOURCE", "")
    if stage == "test" or client or resource:
        require("IDENTITY_EXCHANGE_CLIENT_ID", re.fullmatch(r"[!-~]{1,128}", client))
        try:
            uri = urlsplit(resource)
            valid = uri.scheme == "https" and uri.hostname and not uri.username and uri.port in (443, None)
        except ValueError:
            valid = False
        require("IDENTITY_EXCHANGE_RESOURCE", valid and not re.search(r"[\s#\\]", resource)
                and uri.path.rstrip("/") != "/mcp")
        settings.update(APPSETTING_IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT="token",
                        APPSETTING_IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__0=client,
                        APPSETTING_INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE=resource)
    if not client and mode == "disabled" and not env.get("IDENTITY_APPLICATION_ID"):
        require("IDENTITY_APPLICATION_ID", not env.get("IDENTITY_ADDITIONAL_APPLICATION_IDS"))
        return settings
    apps = [env.get("IDENTITY_APPLICATION_ID", "")]
    extra = env.get("IDENTITY_ADDITIONAL_APPLICATION_IDS", "")
    if extra:
        apps.extend(value.strip() for value in extra.split(","))
    seen = set()
    for index, app in enumerate(apps):
        field = "IDENTITY_ADDITIONAL_APPLICATION_IDS" if index else "IDENTITY_APPLICATION_ID"
        require(field, re.fullmatch(r"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}", app)
                and UUID(app).int and app.lower() not in seen)
        seen.add(app.lower())
        settings[f"APPSETTING_INVOICEIDENTITYOPTIONS__APPLICATIONS__{index}"] = app.lower()
    issuer = env.get("IDENTITY_ASSERTION_ISSUER", "")
    require("IDENTITY_ASSERTION_ISSUER", issuer and issuer.isprintable() and issuer.strip() == issuer)
    pem = env.get("IDENTITY_ASSERTION_PUBLIC_KEY", "").strip()
    require("IDENTITY_ASSERTION_PUBLIC_KEY", re.fullmatch(
        r"-----BEGIN PUBLIC KEY-----\r?\n[A-Za-z0-9+/=\r\n]+\r?\n-----END PUBLIC KEY-----", pem))
    check = subprocess.run(["openssl", "rsa", "-pubin", "-noout"], text=True, input=pem, capture_output=True)
    require("IDENTITY_ASSERTION_PUBLIC_KEY", check.returncode == 0)
    settings.update(APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKENISSUER=issuer,
                    APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY=pem)
    if mode in SCOPES:
        require("MCP_OAUTH_CLIENT_ID", re.fullmatch(r"[A-Za-z0-9._~-]{1,128}", env.get("MCP_OAUTH_CLIENT_ID", "")))
        callback = env.get("MCP_OAUTH_CALLBACK", "")
        require("MCP_OAUTH_CALLBACK", len(callback) <= 2048 and re.fullmatch(r"https://chatgpt\.com/[^\s#*\\]+", callback))
    return settings


def digest(env):
    secret, signing = env.get("MCP_OAUTH_CLIENT_SECRET", ""), env.get("MCP_OAUTH_SIGNING_KEY", "")
    require("MCP_OAUTH_CLIENT_SECRET", re.fullmatch(r"[!-~]{32,512}", secret))
    try:
        key = base64.b64decode(signing, validate=True)
    except ValueError:
        raise SystemExit("Invalid MCP_OAUTH_SIGNING_KEY.") from None
    require("MCP_OAUTH_SIGNING_KEY", len(key) >= 32 and signing != secret and key != secret.encode() and key.hex() != secret.lower())
    return hashlib.sha256(secret.encode()).hexdigest()


def oauth_settings(env, client_digest, key_reference):
    mode = access(env)
    workflow = workflow_permissions(env)
    signed = signed_client_enabled(env)
    if mode == "disabled":
        return {}
    require("MCP client digest", re.fullmatch("[a-f0-9]{64}", client_digest))
    stage = env["AZURE_ENV_NAME"]
    origin = "https://" + HOSTS[stage]
    require("OAuth signing key reference", re.fullmatch(
        rf"https://niobiuminvoicing-kv-{stage}\.vault\.azure\.net/secrets/{KEY_NAME}/[a-fA-F0-9]{{32}}",
        key_reference, re.IGNORECASE))
    prefix = "APPSETTING_INVOICEMCPOAUTHOPTIONS__"
    scopes = SCOPES[mode] + "".join(" invoicing.mcp." + value for value in workflow.split(",") if value)
    options = {"ENABLED": "true", "ISSUER": origin, "RESOURCE": origin + "/mcp",
               "MAXIMUMSTARTSPERMINUTE": "16", "SIGNINGKEY": f"@Microsoft.KeyVault(SecretUri={key_reference})",
               "CLIENTS__0__CLIENTID": env["MCP_OAUTH_CLIENT_ID"], "CLIENTS__0__TYPE": "Confidential",
               "CLIENTS__0__REDIRECTURIS__0": env["MCP_OAUTH_CALLBACK"],
               "CLIENTS__0__CLIENTSECRETSHA256": client_digest, "CLIENTS__0__ALLOWEDSCOPES": scopes}
    if signed == "true":
        options.update({"CLIENTS__1__CLIENTID": SIGNED_CLIENT, "CLIENTS__1__TYPE": "ChatGptClientMetadataDocument",
                        "CLIENTS__1__REDIRECTURIS__0": SIGNED_CALLBACK, "CLIENTS__1__ALLOWEDSCOPES": READ})
    return {prefix + key: value for key, value in options.items()}


def signing_reference(env):
    """Use a versioned reference for rotation. Never pass a raw key to a build or azd."""
    vault = "niobiuminvoicing-kv-" + env["AZURE_ENV_NAME"]

    def azure(*args):
        result = subprocess.run(["az", "keyvault", *args, "--only-show-errors", "--output", "json"],
                                text=True, capture_output=True, timeout=60)
        require("Key Vault access", result.returncode == 0)
        try:
            return json.loads(result.stdout)
        except ValueError:
            raise SystemExit("Invalid vault metadata.") from None

    azure("show", "--resource-group", env["AZURE_RESOURCE_GROUP"], "--name", vault, "--query", "id")
    names = azure("secret", "list", "--vault-name", vault, "--query", "[].name")
    require("vault metadata", isinstance(names, list) and all(isinstance(n, str) for n in names))
    count = sum(name.lower() == KEY_NAME.lower() for name in names)
    require("unique signing key", count <= 1)
    target = ["--vault-name", vault, "--name", KEY_NAME]
    if count:
        existing = azure("secret", "show", *target)
        require("enabled OAuth signing key", existing["attributes"]["enabled"] is True)
        if existing["value"] == env["MCP_OAUTH_SIGNING_KEY"]:
            return existing["id"]
        # Require an existing key to be usable before rotating it.
        try:
            require("existing signing key", len(base64.b64decode(existing["value"], validate=True)) >= 32)
        except (ValueError, TypeError):
            raise SystemExit("Invalid existing OAuth signing key.") from None
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "key"
        path.write_text(env["MCP_OAUTH_SIGNING_KEY"])
        identifier = azure("secret", "set", *target, "--file", str(path), "--query", "id")
    stored = azure("secret", "show", *target)
    require("signing key readback", stored["id"] == identifier and stored["attributes"]["enabled"] is True
            and stored["value"] == env["MCP_OAUTH_SIGNING_KEY"])
    return identifier


def deployment_target(env):
    """A shared deployment principal can access both tiers. Pin the target before any side effects."""
    stage = env.get("AZURE_ENV_NAME")
    group = f"rg-niobium-invoicing-{stage}"
    require("Invoicing deployment target", stage in HOSTS and env.get("AZURE_RESOURCE_GROUP") == group
            and env.get("CUSTOM_DOMAIN_NAME") == HOSTS[stage])
    return stage, group


def prepare(env, expected_storage_identity=None):
    reviewed_version(env)
    user_settings(env)
    # This is a no-cutover release of an existing environment. Refuse a
    # mismatch before any signing-key/registration mutation.
    layout = require_current_item_layout(env)
    stage = env["AZURE_ENV_NAME"]
    active = observed_storage_identity(stage)
    require("historical predecessor only; separate reviewed writer transition required", active[0]=="historical-unmarked")
    require("unchanged exact active writer provenance", expected_storage_identity is None or active == expected_storage_identity)
    # Exercise exclusive creation in this checkout before registration or
    # signing changes. The actual provision uses a fresh binding after build.
    with bind_item_layout(env["AZURE_ENV_NAME"], layout):
        require_compiled_item_layout(env["AZURE_ENV_NAME"], layout, env)
    require_same_active_writer(stage, active)
    require_current_item_layout(env)
    if access(env) == "disabled":
        return "", ""
    hashed = digest(env)
    reference = signing_reference(env)
    oauth_settings(env, hashed, reference)
    return hashed, reference


def reconcile_authorization(env, settings):
    """The AVM site merges settings. Remove only obsolete authorization entries after provisioning."""
    stage, group = deployment_target(env)
    target = ["--resource-group", group, "--name", f"niobiuminvoicing-func-{stage}", "--only-show-errors"]
    command = ["az", "functionapp", "config", "appsettings"]
    scopes = ("INVOICEIDENTITYOPTIONS__", "INVOICEIDENTITYBINDINGOPTIONS__",
              "IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__", "INVOICEMCPOAUTHOPTIONS__CLIENTS__")
    switches = ("INVOICEMCPOAUTHOPTIONS__ENABLED", "IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT")

    def owned(key):
        return key.startswith(scopes) or key in switches

    expected = {name.removeprefix("APPSETTING_"): value for name, value in settings.items()
                if owned(name.removeprefix("APPSETTING_"))}
    # main.bicep explicitly projects false on disabled deployments.
    expected.setdefault("INVOICEMCPOAUTHOPTIONS__ENABLED", "false")

    def read(query):
        result = subprocess.run([*command, "list", *target, "--output", "json", "--query", query],
                                capture_output=True, timeout=90)
        require("authorization settings readback", result.returncode == 0)
        try:
            data = json.loads(result.stdout)
        except ValueError:
            raise SystemExit("Invalid authorization settings readback.") from None
        require("authorization settings readback", isinstance(data, list))
        return data

    def check():
        names = [name for name in read("[].name") if owned(name.upper().replace(":", "__"))]
        require("authorization setting names", len(names) == len(set(names)) and expected.keys() <= set(names))
        # Limit the values returned to those managed by this deployment. Never print them.
        query = "[?contains(`" + json.dumps(list(expected)) + "`, name)].{name:name,value:value}"
        entries = read(query)
        require("authorization setting values", len(entries) == len(expected) and
                {item["name"]: item["value"] for item in entries} == expected)
        return sorted(set(names) - expected.keys())

    stale = check()
    if stale:
        known = (r"INVOICEIDENTITYOPTIONS__(?:APPLICATIONS__[0-9]+|EXCHANGERESOURCE)"
                 r"|INVOICEIDENTITYBINDINGOPTIONS__(?:EXCHANGERESOURCE|BINDINGS__[0-9]+__(?:IDENTITYAPPLICATIONID"
                 r"|IDENTITYSUBJECTID|BILLERID|MANAGEMENTGROUPID|MAYREADMCP|MAYCREATEMCPDRAFTS))"
                 r"|IDENTITYSERVICEOPTIONS__(?:TOKENEXCHANGECLIENTIDS__[0-9]+|ACCESSTOKENENDPOINT)"
                 r"|INVOICEMCPOAUTHOPTIONS__CLIENTS__[0-9]+__(?:CLIENTID|TYPE|REDIRECTURIS__[0-9]+"
                 r"|CLIENTSECRETSHA256|ALLOWEDSCOPES)")
        require("retired authorization setting names", all(re.fullmatch(known, name) for name in stale))
        result = subprocess.run([*command, "delete", *target, "--output", "none", "--setting-names", *stale],
                                capture_output=True, timeout=90)
        require("authorization setting removal", result.returncode == 0)
        require("authorization settings after removal", not check())
    print("Verified the deployed Invoicing group, exchange and OAuth client settings.")


class PublicResponseKind(Enum):
    HTTP = "http"
    UNAVAILABLE = "unavailable"
    INVALID = "invalid"


class PublicObservation(NamedTuple):
    kind: PublicResponseKind
    status: int | None = None
    body: object = None


def _strict_public_json(body):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError("ambiguous public response")
            result[key] = value
        return result

    def reject_nonstandard(_):
        raise ValueError("nonstandard public response")

    return json.loads(body, object_pairs_hook=unique, parse_constant=reject_nonstandard)


def _transient_public_transport(failure):
    reason = failure.reason if isinstance(failure, error.URLError) else failure
    if isinstance(reason, socket.gaierror):
        return reason.errno == socket.EAI_AGAIN
    return isinstance(reason, (TimeoutError, ConnectionError)) or (
        isinstance(reason, OSError) and reason.errno in {
            errno.ETIMEDOUT, errno.ECONNRESET, errno.ECONNREFUSED,
            errno.ECONNABORTED, errno.EHOSTUNREACH, errno.ENETUNREACH, errno.EPIPE})


def _observe_public_response(stage, path, *, strict, timeout):
    """Only this tier's exact HTTPS origin; redirects cannot serve fence evidence."""
    class NoRedirect(request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    target = "https://" + HOSTS[stage] + path
    try:
        opener = request.build_opener(NoRedirect())
        with opener.open(request.Request(target, headers={"Accept": "application/json", "Cache-Control": "no-cache"}), timeout=timeout) as response:
            if response.geturl() != target:
                return PublicObservation(PublicResponseKind.INVALID)
            body = response.read(4097)
            if len(body) > 4096:
                return PublicObservation(PublicResponseKind.INVALID)
            if strict and response.status == 200 and response.headers.get_content_type() != "application/json":
                return PublicObservation(PublicResponseKind.INVALID)
            parsed = _strict_public_json(body) if strict else json.loads(body)
            if strict and not isinstance(parsed, dict):
                return PublicObservation(PublicResponseKind.INVALID)
            return PublicObservation(PublicResponseKind.HTTP, response.status, parsed)
    except error.HTTPError as response:
        # The ordinary public_response contract historically returns the error
        # status without interpreting the body. Strict callers also close it.
        result = (PublicObservation(PublicResponseKind.HTTP, response.code)
                  if response.geturl() == target else PublicObservation(PublicResponseKind.INVALID))
        if strict:
            response.close()
        return result
    except (error.URLError, OSError, ValueError, TypeError) as failure:
        if not strict or _transient_public_transport(failure):
            return PublicObservation(PublicResponseKind.UNAVAILABLE)
        return PublicObservation(PublicResponseKind.INVALID)
    except (http.client.HTTPException, RecursionError):
        if not strict:
            raise
        return PublicObservation(PublicResponseKind.INVALID)


def public_response(stage, path):
    """Existing callers retain the original status/body or (None, None) contract."""
    observed = _observe_public_response(stage, path, strict=False, timeout=10)
    return observed.status, observed.body


def strict_public_response(stage, path, *, timeout=10):
    """Typed sanitized transport state for rollback and release custody; no response body is logged.

    timeout is the admitted per-socket timeout, not a whole-response wall clock.
    The caller independently rejects observations completing past its deadline.
    """
    require("strict public observation timeout", type(timeout) in (int, float) and 0 < timeout <= 10)
    return _observe_public_response(stage, path, strict=True, timeout=timeout)

def deployed_identity(stage):
    status_code, status = public_response(stage, "/health")
    if (status_code != 200 or not isinstance(status, dict) or status.get("status") != "ready"
            or not isinstance(status.get("commit"), str)
            or not re.fullmatch("[a-fA-F0-9]{40}", status["commit"])):
        return None
    version = status.get("billeeWireVersion", 1)
    if type(version) is not int or version not in (1, 2):
        return None
    # Version 2 must explicitly attest the stable private storage/hash codec.
    if version == 2 and (type(status.get("privatePersistenceVersion")) is not int
                         or status["privatePersistenceVersion"] != 1):
        return None
    return version, status["commit"]


FENCE = "AzureWebJobs.InvoiceMcp.Disabled"
OAUTH_ENABLED = "INVOICEMCPOAUTHOPTIONS__ENABLED"
FENCE_TIME = "AzureFunctionsJobHost__functionTimeout"
TOKEN_TTL = "INVOICEMCPOAUTHOPTIONS__ACCESSTOKENLIFETIMESECONDS"


def app_settings_command(env, operation, *args):
    stage, group = deployment_target(env)
    result = subprocess.run(["az", "functionapp", "config", "appsettings", operation,
        "--resource-group", group, "--name", f"niobiuminvoicing-func-{stage}",
        "--only-show-errors", *args], capture_output=True, text=True, timeout=90)
    require("MCP fence app settings " + operation, result.returncode == 0)
    return result.stdout


def fence_settings(env):
    names = [FENCE, OAUTH_ENABLED, TOKEN_TTL, FENCE_TIME]
    query = "[?contains(`" + json.dumps(names) + "`, name)].{name:name,value:value}"
    try:
        rows = json.loads(app_settings_command(env, "list", "--query", query, "--output", "json"))
        settings = {row["name"]: row["value"] for row in rows}
        require("MCP fence settings", len(settings) == len(rows) and all(name in names for name in settings))
        return settings
    except (TypeError, ValueError, KeyError):
        raise SystemExit("Invalid MCP fence settings.") from None


def await_evidence(predicate, label, seconds=180):
    deadline = time.monotonic() + seconds
    while not predicate():
        require(label, time.monotonic() < deadline)
        time.sleep(5)


def fence_closed(env):
    stage, _ = deployment_target(env)
    settings = fence_settings(env)
    return (settings.get(FENCE, "").lower() == "true"
            and settings.get(OAUTH_ENABLED, "").lower() == "false"
            and public_response(stage, "/mcp")[0] == 404
            and public_response(stage, "/.well-known/oauth-authorization-server")[0] == 404)


def fence_wait_seconds(settings):
    raw_ttl = settings.get(TOKEN_TTL, "300")
    require("deployed MCP access token lifetime", isinstance(raw_ttl, str) and raw_ttl.isdigit()
            and 1 <= int(raw_ttl) <= 3600)
    # FC1 defaults to 30 minutes in the checked-in host.json (no override).
    # Never claim a bounded drain when an unbounded or ambiguous override exists.
    raw_timeout = settings.get(FENCE_TIME, "00:30:00")
    match = re.fullmatch(r"(\d{2}):(\d{2}):(\d{2})", raw_timeout or "")
    require("finite deployed Functions invocation timeout", bool(match))
    hours, minutes, seconds = map(int, match.groups())
    drain = hours * 3600 + minutes * 60 + seconds
    require("finite deployed Functions invocation timeout", 0 < drain <= 3600 and minutes < 60 and seconds < 60)
    # First prohibit new calls and refreshes, then give existing calls and access
    # tokens their full prior lifetime. An extra minute accommodates clock skew.
    return max(drain, int(raw_ttl)) + 60


def establish_fence(env):
    stage, _ = deployment_target(env)
    wait_seconds = fence_wait_seconds(fence_settings(env))
    app_settings_command(env, "set", "--settings", FENCE + "=true", OAUTH_ENABLED + "=false", "--output", "none")
    await_evidence(lambda: fence_closed(env), "MCP endpoint and OAuth disabled")
    deadline = time.monotonic() + wait_seconds
    while time.monotonic() < deadline:
        time.sleep(min(15, max(0, deadline - time.monotonic())))
        require("continuous MCP endpoint and OAuth fence", fence_closed(env))
    print("The MCP-only fence remained closed for the bounded access/invocation drain.")


def restore_fence(env, settings, expected_commit, manifest):
    stage, _ = deployment_target(env)
    expected = (2, expected_commit)
    await_evidence(lambda: deployed_identity(stage) == expected and fence_closed(env),
                   "exact renamed binary behind the verified MCP fence", seconds=600)
    enabled = settings.get("APPSETTING_" + OAUTH_ENABLED, "false")
    # The preceding binary/fence wait may be long. Read the selected layout
    # immediately before this existing reopening, and immediately afterward.
    verify_running_writer_contract(stage, manifest)
    verify_release_item_layout(env, manifest)
    app_settings_command(env, "set", "--settings", FENCE + "=false", OAUTH_ENABLED + "=" + enabled, "--output", "none")
    verify_release_item_layout(env, manifest)
    def reopened():
        observed = fence_settings(env)
        return (observed.get(FENCE, "").lower() == "false" and observed.get(OAUTH_ENABLED, "").lower() == enabled
                and deployed_identity(stage) == expected and public_response(stage, "/mcp")[0] == 401
                and public_response(stage, "/.well-known/oauth-authorization-server")[0] == (200 if enabled == "true" else 404))
    await_evidence(reopened, "renamed MCP endpoint restored exactly", seconds=600)
    verify_release_item_layout(env, manifest)
    print("Verified the exact renamed binary and restored the selected MCP policy.")

def guard_billee_cutover(env):
    """One-time gate for relocating the old immutable disablement markers.

    The exact v2 manifest independently declares private persistence ABI 1:
    drafts, issuance operations and creation fingerprints keep identical
    private JSON / hash representations. A populated table is legitimate data,
    not a failure; the cutover must neither delete nor rewrite those records.
    Only the relocated physical CustomerDisablement table must be empty, or
    a separately reviewed create-only marker migration is needed.
    """
    stage, _ = deployment_target(env)
    if reviewed_version(env, publishing=True) != 2:
        return

    require("continuous MCP endpoint and OAuth fence", fence_closed(env))
    key = env.get("APPSETTING_KV_STORAGETABLEOPTIONS__KEY", "")
    require("existing Invoicing Table deployment key", bool(key))
    account = f"niobiuminvoicingstd{stage}"
    child_env = {name: value for name, value in env.items()
                 if not name.startswith(("AZURE_STORAGE_", "APPSETTING_", "MCP_OAUTH_", "REVIEWED_"))}
    child_env.update(AZURE_STORAGE_ACCOUNT=account, AZURE_STORAGE_KEY=key)
    table = "CustomerDisablement"
    command = ["az", "storage", "entity", "query", "--account-name", account,
               "--auth-mode", "key", "--table-name", table,
               "--select", "PartitionKey", "RowKey", "--num-results", "1",
               "--query", "{count:length(items),next:nextMarker}", "--output", "json",
               "--only-show-errors"]
    result = subprocess.run(command, env=child_env, text=True, capture_output=True, timeout=90)
    require("Billee cutover inventory of " + table, result.returncode == 0)
    try:
        evidence = json.loads(result.stdout)
    except (ValueError, TypeError):
        raise SystemExit("Invalid Billee cutover inventory of " + table + ".") from None
    require("complete empty legacy marker representation in " + table,
            isinstance(evidence, dict) and evidence.get("count") == 0
            and "next" in evidence and evidence["next"] in (None, {}))
    print("Verified empty legacy disablement markers; preserve draft/issue/private fingerprint records unchanged.")


def require_legacy_predecessor(env):
    """A version-1 publication cannot reopen an upgraded or interrupted wire."""
    stage, _ = deployment_target(env)
    observed = deployed_identity(stage)
    require("verified existing legacy wire; no ordinary Billee downgrade",
            observed is not None and observed[0] == 1)
    require("no incomplete Billee cutover fence",
            fence_settings(env).get(FENCE, "").lower() != "true")


def observed_package_identity(stage):
    code, health = public_response(stage, "/health")
    if code!=200 or not isinstance(health,dict) or health.get("status")!="ready":
        return None
    return (health.get("commit"),health.get("releaseRun"),health.get("releaseAttempt"),health.get("releasePublisher"))


def requested_item_layout(env):
    stage = env.get("AZURE_ENV_NAME")
    require("fixed predecessor invoice setting tier", stage in HOSTS)
    require("no selectable invoice writer setting", ITEM_LAYOUT_INPUT not in env)
    return "true" if stage == "test" else "false"


@contextmanager
def bind_item_layout(stage, layout):
    """Bind the historical fixed-tier check independently of the environment Azd gives Bicep."""
    require("reviewed invoice item placement", stage in HOSTS and layout == requested_item_layout({"AZURE_ENV_NAME": stage}))
    path = ITEM_LAYOUT_BINDING
    require("invoice item binding directory", path.parent.is_dir() and not path.parent.is_symlink())
    # The one-use file contains only the tier and the validated public Boolean.
    # Do not accept a stale input or follow a pre-existing file or link.
    try:
        binding = path.open("x", encoding="ascii")
    except OSError:
        raise SystemExit("Cannot create a fresh invoice item binding.") from None
    try:
        with binding:
            binding.write(f"{stage}:{layout}")
        yield
    finally:
        path.unlink()


def require_unshadowed_layout_environment(stage):
    root = LAYOUT_AZD_ROOT
    selected = root / stage
    require("unshadowed hosted invoice item compiler inputs", not root.is_symlink() and not selected.is_symlink())
    require("unshadowed hosted invoice item compiler inputs", not root.exists() or root.is_dir())
    config = root / "config.json"
    if config.is_symlink() or config.exists():
        require("unshadowed hosted Azd project configuration", not config.is_symlink() and config.is_file())
        with config.open("rb") as stream:
            raw = stream.read(257)
        require("bounded hosted Azd project configuration", len(raw) <= 256)
        try:
            project = json.loads(raw)
        except (ValueError, RecursionError):
            raise SystemExit("Unverified hosted Azd project configuration.") from None
        require("unshadowed hosted Azd project configuration", isinstance(project,dict)
                and set(project) == {"version","defaultEnvironment"} and type(project["version"]) is int
                and project["version"] == 1 and project["defaultEnvironment"] in ("dev","test","prod"))
    if not selected.exists():
        return
    # Real credential-free azd package may materialize precisely this empty environment.
    # Do not load arbitrary dotenv/JSON: only admit the bounded byte shapes the CLI generated.
    require("unshadowed hosted invoice item compiler inputs", selected.is_dir())
    expected = {".env": (f'AZURE_ENV_NAME="{stage}"\n'.encode("ascii"),),
                ".env.lock": (b"",), "config.json": (b"{}", b"{}\n")}
    entries = {entry.name: entry for entry in selected.iterdir()}
    require("unshadowed hosted invoice item compiler inputs", ".env" in entries and entries.keys() <= expected.keys())
    for name, entry in entries.items():
        allowed = expected[name]
        require("unshadowed hosted invoice item compiler inputs", not entry.is_symlink() and entry.is_file()
                and entry.stat().st_size <= max(map(len, allowed)))
        with entry.open("rb") as stream:
            require("unshadowed hosted invoice item compiler inputs", stream.read(max(map(len, allowed))+1) in allowed)


def copy_verified_layout_modules(compiler, home):
    # Compile from a fresh private snapshot with only the exact reviewed public inputs.
    # Source archives, developer configuration, credentials and unreviewed cache entries are not copied.
    source = compiler.parent / "public-home"
    registry = source / ".bicep/br/mcr.microsoft.com"
    require("isolated public layout module cache", not source.is_symlink() and source.is_dir()
            and all(not part.is_symlink() for part in (source/".bicep", source/".bicep/br", registry)))
    digest = hashlib.sha256()
    for directory in LAYOUT_PUBLIC_MODULES:
        folder = registry / directory
        require("pinned public layout module", not folder.parent.is_symlink() and not folder.is_symlink())
        for name in ("main.json", "manifest", "metadata"):
            relative = Path(directory) / name
            path = registry / relative
            require("pinned public layout module", not path.is_symlink() and path.is_file())
            with path.open("rb") as module:
                content = module.read(4*1024*1024+1)
            require("bounded public layout module", len(content) <= 4*1024*1024)
            digest.update(relative.as_posix().encode() + b"\0" + hashlib.sha256(content).digest())
            destination = home / ".bicep/br/mcr.microsoft.com" / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(content)
    require("reviewed public layout module snapshot", digest.hexdigest() == LAYOUT_MODULE_SNAPSHOT_SHA256)


def verified_layout_azd(env):
    path = Path(env.get("REVIEWED_LAYOUT_AZD",""))
    require("installed reviewed Azure Developer CLI", path.is_absolute() and path.is_file()
            and not path.is_symlink() and os.access(path,os.X_OK))
    with path.open("rb") as binary:
        require("pinned Azure Developer CLI", hashlib.file_digest(binary, "sha256").hexdigest() == LAYOUT_AZD_SHA256)
    return str(path)


@contextmanager
def provision_layout_compiler(stage, layout, env):
    # Azd 1.41.0 honors AZD_BICEP_TOOL_PATH when resolving BuildBicepParam.
    # Do not keep Azure credentials in a compiler home or rely on its global Bicep cache.
    with tempfile.TemporaryDirectory(prefix="iv-azd-layout-") as directory:
        root = Path(directory)
        shim, observed = root/"bicep", root/"compiled"
        module = Path(__file__).resolve()
        expected = Path("infra/main.bicepparam").resolve()
        compiler = env["REVIEWED_LAYOUT_COMPILER"]
        code = (f"#!{sys.executable} -I\nimport os, runpy, sys\n"
                f"policy = runpy.run_path({str(module)!r}, run_name='_bound_release_compiler')\n"
                f"policy['emit_azd_item_layout']({stage!r}, {layout!r}, {compiler!r}, {str(expected)!r}, "
                f"{str(observed)!r}, sys.argv[1:], os.environ, sys.stdout.buffer)\n")
        shim.write_text(code, encoding="utf-8")
        shim.chmod(0o500)
        yield str(shim)
        require("actual verified Azd parameter compilation", observed.is_file() and not observed.is_symlink()
                and observed.read_bytes() == f"{stage}:{layout}".encode())


def emit_azd_item_layout(stage, layout, compiler, expected, receipt, args, env, output):
    build = len(args) == 3 and args[0] == "build-params" and args[2] == "--stdout"
    snapshot = len(args) >= 2 and args[0] == "snapshot"
    require("reviewed Azd Bicep call", (build or snapshot) and Path(args[1]).resolve() == Path(expected)
            and Path("infra/main.bicepparam").resolve() == Path(expected))
    require("same actual Azd placement", env.get("AZURE_ENV_NAME") == stage and requested_item_layout(env) == layout)
    # KV_ values become references in the existing hook and never enter compiler parameters.
    # Only the application's ordinary parameter sources go to the actual compiler; no credentialed home or OIDC.
    ordinary = {"APP_SHORT_NAME", "CUSTOM_DOMAIN_NAME", "SERVICE_BUS_QUEUE_NAMES",
                "STORAGE_TABLE_NAMES", "IS_INTERACTIVE_DEPLOYER"}
    inputs = {k:v for k,v in env.items() if k in ordinary or
              (k.upper().startswith("APPSETTING_") and not k.upper().startswith("APPSETTING_KV_"))}
    if snapshot:
        # Azd's ordinary local validation asks the same binary for a snapshot after
        # reading the verified build. Do not accidentally disable its native checks.
        require("ordinary Azd snapshot after verified build", Path(receipt).is_file()
                and Path(receipt).read_bytes() == f"{stage}:{layout}".encode())
        require_ordinary_azd_snapshot(stage, layout, compiler, expected, args[2:], inputs)
        return
    payload = require_compiled_item_layout(stage, layout, {"REVIEWED_LAYOUT_COMPILER":compiler},
                                           actual_inputs=inputs)
    # Only Azd receives its ordinary compiler output through its named subprocess pipe, not CI logs.
    output.write(payload)
    output.flush()
    Path(receipt).write_bytes(f"{stage}:{layout}".encode())


def bounded_compiler_output(args, env):
    # Actual parameters may contain protected ordinary settings. Keep output off disk, never log it.
    with subprocess.Popen(args, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, umask=0o077) as process:
        try:
            deadline = time.monotonic()+180
            output = bytearray()
            with selectors.DefaultSelector() as ready:
                ready.register(process.stdout, selectors.EVENT_READ)
                while True:
                    left = deadline-time.monotonic()
                    require("timely ordinary layout compilation", left > 0 and ready.select(left))
                    part = os.read(process.stdout.fileno(), 65536)
                    if not part:
                        break
                    require("bounded layout compiler output", len(output)+len(part) <= 32*1024*1024)
                    output.extend(part)
            require("ordinary layout compiler success", process.wait(timeout=max(.01, deadline-time.monotonic())) == 0)
            return bytes(output)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()


@contextmanager
def isolated_layout_compiler(stage, layout, location, inputs):
    compiler = Path(location)
    require("pinned ordinary layout compiler", compiler.is_absolute() and compiler.is_file()
            and not compiler.is_symlink())
    with compiler.open("rb") as source:
        require("pinned ordinary layout compiler",
                hashlib.file_digest(source, "sha256").hexdigest() == LAYOUT_COMPILER_SHA256)
    with tempfile.TemporaryDirectory(prefix="iv-layout-") as home:
        copy_verified_layout_modules(compiler, Path(home))
        # Never discover a compiler config in an ancestor, repository or developer
        # home that changes module aliases/cache/extension selection.
        (Path(home)/"bicepconfig.json").write_text("{}", encoding="ascii")
        child = {"HOME": home, "AZURE_CONFIG_DIR": str(Path(home) / "azure"),
                 "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(Path(home) / "bundle"),
                 "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "AZURE_ENV_NAME": stage}
        if inputs is not None:
            child.update(inputs)
        yield str(compiler), child


def require_ordinary_azd_snapshot(stage, layout, compiler, expected, args, inputs):
    # Pinned Azd's local provision validation sends this subset only, never a cloud
    # deploy command. It reads and removes the sibling snapshot produced by Bicep.
    require("ordinary snapshot option pairs", len(args) % 2 == 0 and len(args) <= 6)
    pairs = dict(zip(args[::2],args[1::2]))
    require("ordinary snapshot options", len(pairs)*2 == len(args) and
            set(pairs) <= {"--subscription-id","--resource-group","--location"} and
            ("--subscription-id" not in pairs or re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}",pairs["--subscription-id"])) and
            ("--resource-group" not in pairs or pairs["--resource-group"] == "rg-niobium-invoicing-"+stage) and
            ("--location" not in pairs or re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 -]{0,63}",pairs["--location"])))
    target = Path(expected).with_suffix(".snapshot.json")
    # Never overwrite a stale output or follow a link. Limit ordinary transient
    # snapshot visibility before Azd reads it, including when the compiler fails.
    try:
        fd = os.open(target, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    except OSError:
        raise SystemExit("Cannot create a fresh local Azd validation snapshot.") from None
    os.close(fd)
    try:
        with isolated_layout_compiler(stage, layout, compiler, inputs) as (binary, child):
            bounded_compiler_output([binary,"snapshot",expected,*args,"--mode","overwrite",
                                     "--config",str(Path(child["HOME"])/"bicepconfig.json")],child)
        require("ordinary local validation snapshot", target.is_file() and not target.is_symlink()
                and 0 < target.stat().st_size <= 64*1024*1024)
    except BaseException:
        target.unlink(missing_ok=True)
        raise


def require_compiled_item_layout(stage, layout, env, *, actual_inputs=None):
    """Certify the ordinary placement selected by this checkout, not just the live setting."""
    require("canonical invoice item placement", stage in HOSTS and layout in ("true", "false"))
    # Before any fence use only the known fresh project state. An in-progress Azd
    # process may persist its normal location/subscription before invoking Bicep.
    # At that boundary inspect the actual provided inputs and compiled output instead.
    require("ordinary default Bicep configuration", not Path("bicepconfig.json").is_symlink()
            and not Path("bicepconfig.json").exists() and not any(Path("infra").rglob("bicepconfig.json")))
    if actual_inputs is None:
        require_unshadowed_layout_environment(stage)
        snapshot = Path("infra/main.snapshot.json")
        require("fresh local validation output", not snapshot.exists() and not snapshot.is_symlink())
    backup = Path("infra/main.bicepparam.backup")
    source_param = Path("infra/main.bicepparam")
    require("regular parameter source", source_param.is_file() and not source_param.is_symlink())
    require("expected parameter hook boundary", not backup.is_symlink() and
            (not backup.exists() if actual_inputs is None else backup.is_file()))
    try:
        with isolated_layout_compiler(stage, layout, env.get("REVIEWED_LAYOUT_COMPILER",""), actual_inputs) as (compiler, child):
            raw = bounded_compiler_output([compiler, "build-params", "infra/main.bicepparam",
                                           "--no-restore", "--stdout", "--config",
                                           str(Path(child["HOME"])/"bicepconfig.json")], child)
        envelope = json.loads(raw)
        template = json.loads(envelope["templateJson"])
        params = json.loads(envelope["parametersJson"])["parameters"]
        require_compiled_layout_contract(stage, layout, params, template)
        return raw if actual_inputs is not None else None
    except (KeyError, IndexError, TypeError, OSError, ValueError, RecursionError, subprocess.TimeoutExpired):
        raise SystemExit("Unverified compiled ordinary invoice placement.") from None


def require_compiled_layout_contract(stage, layout, params, template):
    require("compiled invoice target", type(params) is dict and params.get("environmentName") == {"value":stage})
    v = template["variables"]
    rows = v.get("scopedItemPilotSettings")
    require("reviewed compiled placement mapping", v.get("scopedItemPilotSetting") == ITEM_LAYOUT_SETTING
            and type(rows) is list and len(rows) == 1 and type(rows[0]) is dict
            and set(rows[0]) == {"name", "value"} and rows[0]["name"] == "[variables('scopedItemPilotSetting')]")
    app = template["resources"]["app"]["properties"]
    incoming = app["parameters"]["appSettings"]["value"]
    configs = app["template"]["resources"]["functionApp"]["properties"]["parameters"]["configs"]["value"]
    # Pin the two expressions that route and reserve the setting, then close their
    # five indirect name-bearing contributions below. The other contributors have
    # literal key names in these pinned expressions. Unrelated infra may still change.
    require("reviewed compiled Function App settings projection", type(incoming) is str
            and hashlib.sha256(incoming.encode()).hexdigest() == LAYOUT_APP_PROJECTION_SHA256
            and hashlib.sha256(json.dumps(configs, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
            == LAYOUT_SITE_PROJECTION_SHA256)
    # Do not trust just the projection text: ARM resolves these variables when
    # concatenating settings. Another contributor could otherwise add the same key,
    # a case/colon alias or a KV_ alias. Pin the complete definitions, including
    # both conditional branches, without hashing independent template resources.
    require("reviewed compiled Function App settings contributors", all(
        name in v and hashlib.sha256(json.dumps(v[name], sort_keys=True,
                                                separators=(",", ":")).encode()).hexdigest() == fingerprint
        for name, fingerprint in LAYOUT_CONTRIBUTOR_SHA256.items()))
    key = "useBillerScopedItemsForNewInvoices"
    expr = rows[0]["value"]
    # The rejected externally selected writer layout is not an admitted template.
    # Keep the predecessor's exact compiled tier-derived configuration until a
    # separately reviewed writer transition; the restored writer ignores it.
    require("reviewed predecessor layout contract", key not in template["parameters"] and key not in params
            and expr == "[if(equals(parameters('environmentName'), 'test'), 'true', 'false')]")
    require("effective compiled invoice item writer mode (no cutover)", (stage == "test") is (layout == "true"))


def read_existing_item_layout(env):
    # One CLI-projected result: names are needed to detect normalized aliases
    # but only the exact canonical reviewed nonsecret setting may return its
    # value. The underlying Azure list reads settings; never print its output
    # or claim this is a credential-free metadata operation.
    flag = ITEM_LAYOUT_SETTING
    query = f"[].{{name:name,value:(name=='{flag}' && value)}}"
    def unique_object(pairs):
        value = {}
        for name, item in pairs:
            require("invoice item writer readback fields", name not in value)
            value[name] = item
        return value
    try:
        raw = app_settings_command(env, "list", "--query", query, "--output", "json")
        require("invoice item writer readback size", type(raw) is str and len(raw.encode("utf-8")) <= 256 * 1024)
        rows = json.loads(raw, object_pairs_hook=unique_object)
        require("invoice item writer readback shape", type(rows) is list and 0 < len(rows) <= 4096)
        candidates = []
        for row in rows:
            require("invoice item writer readback row", type(row) is dict and set(row) == {"name", "value"})
            name, value = row["name"], row["value"]
            require("invoice item writer readback name", type(name) is str and 0 < len(name) <= 1024)
            # The JMESPath boolean short-circuit projects false, not a value,
            # for every other name. Reject a different response shape without
            # logging it. Case, colon and Key Vault-input aliases are conflicts.
            require("invoice item writer readback projection", name == flag or value is False)
            normalized = name.casefold().replace("__", ":")
            if normalized.removeprefix("kv_") == flag.casefold().replace("__", ":"):
                candidates.append(row)
        require("unique canonical invoice item writer mode", len(candidates) == 1 and
                candidates[0]["name"] == flag and type(candidates[0]["value"]) is str and
                candidates[0]["value"] in ("true", "false"))
        return candidates[0]["value"]
    except (TypeError, KeyError, ValueError, AttributeError, UnicodeError, RecursionError, OverflowError,
            subprocess.SubprocessError, OSError):
        raise SystemExit("Invalid invoice item writer mode readback.") from None


def require_current_item_layout(env):
    expected = requested_item_layout(env)
    require("current invoice item writer mode (no cutover)", read_existing_item_layout(env) == expected)
    return expected


def observed_storage_identity(stage, *, allow_unavailable=False):
    observed = strict_public_response(stage, "/health")
    if allow_unavailable and (observed.kind == PublicResponseKind.UNAVAILABLE or
            observed.kind == PublicResponseKind.HTTP and observed.status in (502,503,504)):
        return None
    health = observed.body
    require("ready exact storage-contract observation", observed.kind == PublicResponseKind.HTTP and
            observed.status == 200 and type(health) is dict and health.get("status") == "ready")
    canonical={"status","commit","releaseRun","releaseAttempt","releasePublisher","billeeWireVersion","privatePersistenceVersion","mcpOAuthChallengeVersion","invoiceIdAdmissionContract"}
    require("canonical immutable release health property names",not any(key not in canonical and key.casefold() in {name.casefold() for name in canonical} for key in health))
    wire=tuple(health.get(key) for key in ("billeeWireVersion","privatePersistenceVersion","mcpOAuthChallengeVersion"))
    require("known immutable health wire and persistence contract",all(type(value) is int for value in wire) and wire==(2,1,1))
    source,publisher,run,attempt=(health.get("commit"),health.get("releasePublisher"),health.get("releaseRun"),health.get("releaseAttempt"))
    require("known exact running immutable provenance",isinstance(source,str) and re.fullmatch("[0-9a-f]{40}",source) and
            isinstance(publisher,str) and re.fullmatch("[0-9a-f]{40}",publisher) and
            isinstance(run,str) and re.fullmatch("[1-9][0-9]{0,15}",run) and
            isinstance(attempt,str) and re.fullmatch("[1-9][0-9]{0,3}",attempt))
    # Absence is a historical observation, not evidence of ABI1 generally.
    # This predecessor-only publisher cannot make ABI2 active at all. The
    # separately reviewed first activation must positively authenticate the
    # current historical release receipt/PE and every future ABI2 transition.
    marker="historical-unmarked"
    if "invoiceIdAdmissionContract" in health:
        require("known immutable invoice admission marker",health["invoiceIdAdmissionContract"]=="2")
        marker="restored-marked"
    return marker,source,publisher,run,attempt


def require_writer_compatibility(stage,manifest, expected=None):
    current=observed_storage_identity(stage)
    # The first activation is separately gated on positively authenticated
    # historical ABI1 native current package receipt/PE. This controller can
    # publish only verified ABI1 artifacts and never ABI2, including same ABI2.
    # Unmarked health by itself must not be a universal ABI classifier.
    require("historical predecessor only; separate reviewed writer transition required",
            current[0]=="historical-unmarked" and manifest.storageContract==1)
    require("unchanged exact active writer provenance", expected is None or current == expected)
    return current


def verify_running_writer_contract(stage,manifest):
    require("exact deployed invoice storage writer contract and package provenance",
            manifest.storageContract==1 and observed_storage_identity(stage)==("historical-unmarked",manifest.source,manifest.publisher,
                                               str(manifest.run),str(manifest.attempt)))



def require_same_active_writer(stage, expected, *, wait=False):
    def same():
        observed = observed_storage_identity(stage, allow_unavailable=wait)
        if observed is None:
            return False
        require("unchanged exact active writer provenance", observed == expected)
        return True
    if wait:
        await_evidence(same, "active writer remains ready", seconds=600)
    else:
        same()


def manifest_item_layout_value(manifest):
    # Historical configuration remains fixed even when the binary no longer
    # uses this setting. Its value does not select the compiled storage ABI.
    require("manifest predecessor configuration tier", manifest.environment in HOSTS)
    require("manifest invoice storage writer contract", manifest.storageContract in (1, 2))
    expected = "biller-scoped-write" if manifest.storageContract == 1 and manifest.environment == "test" else "legacy-write"
    require("manifest invoice item writer mode", manifest.itemLayout == expected)
    return "true" if manifest.environment == "test" else "false"


def verify_release_item_layout(env, manifest):
    require("reviewed predecessor invoice writer configuration", read_existing_item_layout(env) == manifest_item_layout_value(manifest))


@contextmanager
def clean_build_environment(env, directory):
    # Local package and prepackage hook do not provision or deploy. Inherit only
    # public toolchain locations and immutable assembly provenance; never give
    # a build application settings, Key Vault values, OAuth/fixture credentials,
    # GitHub OIDC request tokens, or the authorized Azure CLI/azd home.
    allowed={"PATH","DOTNET_ROOT","DOTNET_ROOT_X64","DOTNET_INSTALL_DIR","NUGET_PACKAGES","LANG","LC_ALL","LC_CTYPE",
             "SYSTEMROOT","SSL_CERT_FILE","REQUESTS_CA_BUNDLE","RUNNER_TOOL_CACHE","GITHUB_WORKSPACE",
             "SourceRevisionId","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT","BUILD_BUILDNUMBER","AZURE_ENV_NAME"}
    result={name:value for name,value in env.items() if name in allowed}
    if "NUGET_PACKAGES" not in result and env.get("HOME"):
        result["NUGET_PACKAGES"]=str(Path(env["HOME"])/".nuget/packages")
    root=Path(directory)/"build-home"
    root.mkdir(mode=0o700)
    for folder in ("azure","azd","dotnet","tmp"):
        (root/folder).mkdir(mode=0o700)
    result.update(HOME=str(root),USERPROFILE=str(root),AZURE_CONFIG_DIR=str(root/"azure"),AZD_CONFIG_DIR=str(root/"azd"),
                  DOTNET_CLI_HOME=str(root/"dotnet"),TMPDIR=str(root/"tmp"),RUNNER_TEMP=str(root/"tmp"),
                  DOTNET_CLI_TELEMETRY_OPTOUT="1",DOTNET_NOLOGO="1",RELEASE_PUBLISHER_SHA=env["REVIEWED_RELEASE_PUBLISHER_SHA"])
    # Microsoft.Testing.Platform uses a Unix-domain socket for each test
    # worker. The isolated RUNNER_TEMP/build-home path can exceed the native
    # 103-byte socket limit. Keep only that pipe path separately short/private;
    # never inherit a developer's pipe directory or relax the isolated homes.
    with tempfile.TemporaryDirectory(prefix="ivp-", dir="/tmp" if os.name == "posix" else None) as pipes:
        if os.name == "posix":
            require("short private testing-platform pipe path",
                    len(os.fsencode(Path(pipes) / ("0" * 32))) <= 103)
        result["TESTINGPLATFORM_PIPE_DIRECTORY"] = pipes
        yield result


def publish(env):
    stage, _ = deployment_target(env)
    requested_layout = requested_item_layout(env)
    version = reviewed_version(env, publishing=True)
    settings = user_settings(env)
    if stage == "test":
        require("reviewed TEST policy", env.get("REVIEWED_OAUTH_ACCESS") == access(env)
                and env.get("REVIEWED_OAUTH_WORKFLOW_PERMISSIONS", "") == workflow_permissions(env)
                and env.get("REVIEWED_OAUTH_TEST_SIGNED_CHATGPT", "false") == signed_client_enabled(env))
        require("same prepared TEST invoice item writer mode",
                env.get("REVIEWED_ITEM_LAYOUT_VALUE") == requested_layout)
    active = observed_storage_identity(stage)
    require("historical predecessor only; separate reviewed writer transition required", active[0]=="historical-unmarked")
    if stage == "test":
        require("same prepared TEST active writer provenance",
                env.get("REVIEWED_PREDECESSOR_IDENTITY") == ":".join(map(str, active)))
    require_current_item_layout(env)
    # TEST preparation used a different trusted-main runner. On both tiers
    # prove this candidate's actual known-safe predecessor parameters before
    # even a local package build or production signing-reference mutation.
    with bind_item_layout(stage, requested_layout):
        require_compiled_item_layout(stage, requested_layout, env)
    expected_commit = env.get("SourceRevisionId", "")
    capture_policy = env.get("CAPTURE_RELEASE_OAUTH_POLICY") == "true"
    if capture_policy:
        require("reviewed manual OAuth reconciliation context", env.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
                and env.get("GITHUB_REF") == "refs/heads/main" and version == 2 and access(env) in SCOPES)
    if version == 1:
        require_legacy_predecessor(env)
    if version == 2:
        require("exact candidate source revision", bool(re.fullmatch("[a-fA-F0-9]{40}", expected_commit)))
    azd = verified_layout_azd(env)
    # Admission of candidate bytes precedes any PROD signing-reference mutation.
    # Validate credential syntax without calling Key Vault. TEST's separately
    # admitted pinned-main prepare retains its existing earlier signing action.
    if stage == "prod" and access(env) != "disabled":
        digest(env)
    require_same_active_writer(stage, active)
    require_current_item_layout(env)
    environment = {name: value for name, value in env.items() if not name.startswith(("MCP_OAUTH_", "REVIEWED_", "TEST_")) and name != "AZD_BICEP_TOOL_PATH"}
    require("exact release publisher", bool(re.fullmatch("[a-f0-9]{40}", env.get("REVIEWED_RELEASE_PUBLISHER_SHA", ""))))
    with tempfile.TemporaryDirectory(prefix="release-package-", dir=env["RUNNER_TEMP"]) as directory:
        package = Path(directory) / "niobiuminvoicing.zip"
        with clean_build_environment(env, directory) as build_environment:
            subprocess.run([azd, "package", "niobiuminvoicing", "--environment", stage, "--output-path", str(package), "--no-prompt"],
                           check=True, env=build_environment)
        manifest = create_manifest(package, env, version)
        require("same requested and custody invoice item writer mode",
                manifest_item_layout_value(manifest) == requested_layout)
        require_writer_compatibility(stage, manifest, expected=active)
        require_current_item_layout(env)
        with bind_item_layout(stage, requested_layout):
            require_compiled_item_layout(stage, requested_layout, env)
        require_same_active_writer(stage, active)
        require_current_item_layout(env)
        if stage == "prod":
            hashed, reference = prepare(env, active)
        else:
            hashed, reference = env.get("REVIEWED_CLIENT_DIGEST", ""), env.get("REVIEWED_KEY_REFERENCE", "")
        settings.update(oauth_settings(env, hashed, reference))
        require_same_active_writer(stage, active)
        # Claim the path again after packaging and before any legacy fence
        # mutation. Keep it for the entire provision, including recompilation.
        with bind_item_layout(stage, requested_layout):
            require_compiled_item_layout(stage, requested_layout, env)
            cutover = False
            if version == 1:
                require_legacy_predecessor(env)
            if version == 2:
                observed = deployed_identity(stage)
                require("existing deployed wire version", observed is not None)
                if observed[0] == 1:
                    # Do not mutate the existing wire fence if the separately
                    # configured ordinary item layout became inconsistent.
                    require_current_item_layout(env)
                    require_same_active_writer(stage, active)
                    require_current_item_layout(env)
                    establish_fence(env)
                    guard_billee_cutover(env)
                    cutover = True
                elif fence_settings(env).get(FENCE, "").lower() == "true":
                    # A failed prior activation may leave the new binary behind its fence.
                    # Keep both gates closed until this exact revision is verified.
                    require("existing MCP fence", fence_closed(env))
                    cutover = True
            staged = dict(settings)
            if cutover:
                staged["APPSETTING_" + FENCE] = "true"
                staged["APPSETTING_" + OAUTH_ENABLED] = "false"
            # Recheck immediately before infrastructure mutation. This is a
            # fresh observation under the existing deployment lock, not a claim
            # of atomic exclusion of external configuration writers.
            require_current_item_layout(env)
            require_compiled_item_layout(stage, requested_layout, env)
            require_same_active_writer(stage, active)
            require_current_item_layout(env)
            with provision_layout_compiler(stage, requested_layout, env) as compiler:
                subprocess.run([azd, "provision", "--environment", stage, "--no-state", "--no-prompt"], check=True,
                               env=environment | staged | {"AZD_BICEP_TOOL_PATH": compiler})
        verify_release_item_layout(env, manifest)
        require_same_active_writer(stage, active, wait=True)
        require_current_item_layout(env)
        reconcile_authorization(env, staged)
        if cutover:
            await_evidence(lambda: fence_closed(env), "MCP fence retained through provisioning")
        verify_release_item_layout(env, manifest)
        require_same_active_writer(stage, active, wait=True)
        require_current_item_layout(env)
        # The active Flex deployment container is verified distinct. Preserve and
        # independently re-read these exact ZIP bytes before publishing them.
        custody = AzureCustody(stage, env)
        custody.retain(manifest, package)
        # Preserve the digest receipt even if the following publish/health
        # step fails. It identifies a *retained* artifact, not an accepted
        # release; the original run's required acceptance is separate.
        write_receipt(manifest, env)
        manifest.verify_file(package)
        # Retaining and proving immutable custody may be slow. A newly
        # observed mismatch must refuse before releasing these bytes.
        verify_release_item_layout(env, manifest)
        require_same_active_writer(stage, active)
        require_current_item_layout(env)
        subprocess.run([azd, "deploy", "niobiuminvoicing", "--environment", stage, "--from-package", str(package), "--no-prompt"],
                       check=True, env=environment | staged)
        manifest.verify_file(package)
        verify_release_item_layout(env, manifest)
        if cutover:
            restore_fence(env, settings, expected_commit, manifest)
        elif version == 2:
            await_evidence(lambda: deployed_identity(stage) == (2, expected_commit),
                           "exact deployed wire version", seconds=600)
        verify_release_item_layout(env, manifest)
        expected_storage = ("historical-unmarked", manifest.source, manifest.publisher,
                            str(manifest.run), str(manifest.attempt))
        await_evidence(lambda: observed_storage_identity(stage, allow_unavailable=True) == expected_storage,
                       "exact deployed immutable package identity", seconds=600)
        # A lengthy health observation does not prove the setting stayed
        # unchanged. Preserve uncertainty rather than certifying drift.
        verify_release_item_layout(env, manifest)
        verify_running_writer_contract(stage, manifest)
        if capture_policy:
            # The manual workflow will still run its normal TEST/PROD verification
            # before the separate optional reconciliation step. No raw key in outputs.
            require("resolved deployed OAuth client and reference", bool(hashed) and bool(reference))
            with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                output.write(f"reconciliation-digest={hashed}\nreconciliation-reference={reference}\n")


if __name__ == "__main__":
    if sys.argv[1:] == ["prepare-test"] and os.environ["AZURE_ENV_NAME"] == "test":
        predecessor = observed_storage_identity("test")
        hashed, reference = prepare(os.environ, predecessor)
        require_same_active_writer("test", predecessor)
        with open(os.environ["GITHUB_OUTPUT"], "a") as outputs:
            outputs.write(f"access={access(os.environ)}\ndigest={hashed}\nreference={reference}\n"
                          f"workflow-permissions={workflow_permissions(os.environ)}\n"
                          f"signed-chatgpt={signed_client_enabled(os.environ)}\n"
                          f"item-layout={requested_item_layout(os.environ)}\n"
                          f"predecessor-identity={':'.join(map(str, predecessor))}\n")
    elif sys.argv[1:] == ["verify-item-layout"]:
        require_current_item_layout(os.environ)
        stage, _ = deployment_target(os.environ)
        observed = observed_storage_identity(stage)
        require("historical predecessor only; separate reviewed writer transition required", observed[0]=="historical-unmarked")
        require("same prepared active writer provenance", os.environ.get("REVIEWED_PREDECESSOR_IDENTITY")
                == ":".join(map(str, observed)))
        require_current_item_layout(os.environ)
        print("Existing ordinary invoice item writer mode verified.")
    elif sys.argv[1:] == ["publish"]:
        publish(os.environ)
    else:
        raise SystemExit("Expected prepare-test, verify-item-layout or publish.")
