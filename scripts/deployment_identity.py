"""Project registered applications and optional MCP client policy, never individual billers."""
import base64
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.parse import urlsplit
from urllib import request, error
from uuid import UUID

HOSTS = {"test": "test.api.invoicing.niobium.co.nz", "prod": "api.invoicing.niobium.co.nz"}
READ = "invoicing.mcp.read"
SCOPES = {"read": READ, "read-draft": READ + " invoicing.mcp.draft"}
WORKFLOW_PERMISSIONS = ("directory", "customers", "billees", "issue")
WORKFLOW_SETTING = "MCP_OAUTH_WORKFLOW_PERMISSIONS"
KEY_NAME = "INVOICEMCPOAUTHOPTIONS--SIGNINGKEY"


def require(name, valid):
    if not valid:
        raise SystemExit("Missing or invalid " + name + ".")


def access(env):
    mode = env.get("MCP_OAUTH_ACCESS") or "disabled"
    require("MCP_OAUTH_ACCESS", mode == "disabled" or mode in SCOPES)
    return mode


def workflow_permissions(env):
    """Canonicalize the separately opted-in scopes; never infer them from a base mode."""
    raw = env.get(WORKFLOW_SETTING, "")
    if raw == "":
        return ""
    values = raw.split(",")
    require(WORKFLOW_SETTING, access(env) in SCOPES and len(values) == len(set(values))
            and all(value in WORKFLOW_PERMISSIONS for value in values)
            and not {"customers", "billees"}.issubset(values))
    return ",".join(value for value in WORKFLOW_PERMISSIONS if value in values)


def user_settings(env):
    stage = env["AZURE_ENV_NAME"]
    require("CUSTOM_DOMAIN_NAME", stage in HOSTS and env["CUSTOM_DOMAIN_NAME"] == HOSTS[stage])
    mode = access(env)
    workflow_permissions(env)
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


def prepare(env):
    deployment_target(env)
    user_settings(env)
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


def deployed_billee_contract(stage):
    """A deployed binary, not proposed settings, establishes completed cutover."""
    class NoRedirect(request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    target = "https://" + HOSTS[stage] + "/health"
    try:
        opener = request.build_opener(NoRedirect())
        with opener.open(request.Request(target, headers={"Accept": "application/json", "Cache-Control": "no-cache"}), timeout=10) as response:
            if response.status != 200 or response.geturl() != target:
                return False
            body = response.read(4097)
            if len(body) > 4096:
                return False
            status = json.loads(body)
            return (isinstance(status, dict) and status.get("status") == "ready"
                    and type(status.get("billeeWireVersion")) is int and status["billeeWireVersion"] == 2
                    and re.fullmatch("[a-fA-F0-9]{40}", status.get("commit", "") or "") is not None)
    except (error.URLError, OSError, ValueError, TypeError):
        return False


def guard_billee_cutover(env):
    """One-time gate for replacing the old directory representation.

    Run with old writers quiesced. A healthy, already-renamed deployed binary
    establishes completed cutover, so subsequent releases may retain legitimate
    new drafts/operations. No key is printed or passed on the command line.
    """
    stage, _ = deployment_target(env)
    if "billees" not in workflow_permissions(env).split(","):
        return
    if deployed_billee_contract(stage):
        return

    key = env.get("APPSETTING_KV_STORAGETABLEOPTIONS__KEY", "")
    require("existing Invoicing Table deployment key", bool(key))
    account = f"niobiuminvoicingstd{stage}"
    child_env = {name: value for name, value in env.items()
                 if not name.startswith(("AZURE_STORAGE_", "APPSETTING_", "MCP_OAUTH_", "REVIEWED_"))}
    child_env.update(AZURE_STORAGE_ACCOUNT=account, AZURE_STORAGE_KEY=key)
    for table, predicate in (
        ("CustomerDisablement", None),
        ("InvoiceDraft", None),
        ("InvoiceIssueOperation", None),
        ("Billee", "CreationFingerprint gt ''"),
    ):
        command = ["az", "storage", "entity", "query", "--account-name", account,
                   "--auth-mode", "key", "--table-name", table,
                   "--select", "PartitionKey", "RowKey", "--num-results", "1",
                   "--query", "{count:length(items),next:nextMarker}", "--output", "json",
                   "--only-show-errors"]
        if predicate:
            command.extend(["--filter", predicate])
        result = subprocess.run(command, env=child_env, text=True, capture_output=True, timeout=90)
        require("Billee cutover inventory of " + table, result.returncode == 0)
        try:
            evidence = json.loads(result.stdout)
        except (ValueError, TypeError):
            raise SystemExit("Invalid Billee cutover inventory of " + table + ".") from None
        require("complete empty legacy representation in " + table,
                isinstance(evidence, dict) and evidence.get("count") == 0
                and "next" in evidence and evidence["next"] in (None, {}))
    print("Verified empty legacy Billee representations before cutover.")


def publish(env):
    deployment_target(env)
    settings = user_settings(env)
    if env["AZURE_ENV_NAME"] == "prod":
        guard_billee_cutover(env)
        hashed, reference = prepare(env)
    else:
        require("reviewed TEST policy", env.get("REVIEWED_OAUTH_ACCESS") == access(env)
                and env.get("REVIEWED_OAUTH_WORKFLOW_PERMISSIONS", "") == workflow_permissions(env))
        guard_billee_cutover(env)
        hashed, reference = env.get("REVIEWED_CLIENT_DIGEST", ""), env.get("REVIEWED_KEY_REFERENCE", "")
    settings.update(oauth_settings(env, hashed, reference))
    environment = {name: value for name, value in env.items() if not name.startswith(("MCP_OAUTH_", "REVIEWED_", "TEST_"))}
    for command in (["package"], ["provision", "--no-state"], ["deploy"]):
        subprocess.run(["azd", *command, "--no-prompt"], check=True, env=environment | settings)
        if command[0] == "provision":
            reconcile_authorization(env, settings)


if __name__ == "__main__":
    if sys.argv[1:] == ["prepare-test"] and os.environ["AZURE_ENV_NAME"] == "test":
        hashed, reference = prepare(os.environ)
        with open(os.environ["GITHUB_OUTPUT"], "a") as outputs:
            outputs.write(f"access={access(os.environ)}\ndigest={hashed}\nreference={reference}\n"
                          f"workflow-permissions={workflow_permissions(os.environ)}\n")
    elif sys.argv[1:] == ["publish"]:
        publish(os.environ)
    else:
        raise SystemExit("Expected prepare-test or publish.")
