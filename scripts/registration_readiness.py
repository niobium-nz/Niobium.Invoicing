"""Inspect a deployed Invoicing tier without signing in, reading profiles or sending mail."""
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path
from uuid import UUID

import deployment_identity

SENDER_ROLES = {
    "69a216fc-b8fb-44d8-bc22-1f3c2cd27a39",  # Azure Service Bus Data Sender
    "090c5cfd-751d-490a-894a-3ce6f1109419",  # Azure Service Bus Data Owner
}


class Unverified(Exception):
    """Only fixed diagnostics may be reported to the workflow."""


def read_error(stderr):
    # Azure CLI can replace a Storage 403 service code with a user-facing
    # explanation. Report only known classes, never the raw error or resource.
    errors = (
        ("read permission denied", (b"AuthorizationFailed", b"AuthorizationPermissionMismatch",
                                    b"You do not have the required permissions needed to perform this operation")),
        ("access denied, check storage network rules", (b"AuthorizationFailure", b"blocked by network rules")),
        ("authentication failed", (b"AuthenticationFailed", b"Authentication failure.")),
        ("resource not found", (b"ResourceNotFound", b"BlobNotFound", b"TableNotFound", b"ContainerNotFound",
                                b"The specified resource does not exist", b"The specified entity does not exist")),
        ("unsupported CLI arguments", (b"unrecognized arguments:", b"the following arguments are required:")),
    )
    for label, patterns in errors:
        if any(pattern in stderr for pattern in patterns):
            return label
    return "Azure read failed"


def azure(*args):
    # Never forward Azure metadata, provider errors or template content to a log.
    target = {("storage", "entity", "show"): "template row",
              ("storage", "blob", "download"): "template body"}.get(args[:3], "resource metadata")
    try:
        result = subprocess.run(["az", *args, "--only-show-errors", "--output", "json"],
                                capture_output=True, timeout=60)
        if result.returncode:
            raise Unverified(f"{target}, {read_error(result.stderr)}")
        return json.loads(result.stdout) if result.stdout else None
    except (OSError, subprocess.TimeoutExpired, ValueError):
        raise Unverified(f"{target}, Azure read unavailable") from None


def sender_access(stage):
    identity_group = f"rg-niobium-identity-{stage}"
    namespace = f"niobiumnotify-sb-{stage}"
    assigned = azure("functionapp", "identity", "show", "--resource-group", identity_group,
                     "--name", f"niobiumidentity-func-{stage}", "--query", "userAssignedIdentities")
    suffix = f"/resourcegroups/{identity_group}/providers/microsoft.managedidentity/userassignedidentities/niobiumidentity-id-{stage}"
    users = [v.get("principalId") for k, v in (assigned or {}).items() if k.lower().endswith(suffix)]
    if len(users) != 1 or not users[0] or not UUID(users[0]).int:
        raise Unverified("expected managed identity not attached")
    principal = str(UUID(users[0]))
    namespaces = azure("servicebus", "namespace", "list", "--query", f"[?name=='{namespace}'].id")
    if not namespaces or len(namespaces) != 1:
        raise Unverified("Notification namespace not found or not visible")
    match = re.fullmatch(r"/subscriptions/[^/]+/resourceGroups/([^/]+)/providers/Microsoft.ServiceBus/namespaces/"
                         + namespace, namespaces[0], re.IGNORECASE)
    if not match:
        raise Unverified("unexpected namespace identifier")
    queue = azure("servicebus", "queue", "show", "--resource-group", match[1],
                  "--namespace-name", namespace, "--name", "notifycommand", "--query", "{id:id,status:status}")
    if queue["id"].lower() != namespaces[0].lower() + "/queues/notifycommand":
        raise Unverified("unexpected queue identifier")
    if queue["status"] not in ("Active", "ReceiveDisabled"):
        raise Unverified("queue not accepting sends")
    # Query ARM only. No principal name resolution, data-plane client or test send.
    grants = azure("role", "assignment", "list", "--scope", queue["id"], "--include-inherited",
                   "--assignee-object-id", principal, "--fill-principal-name", "false",
                   "--fill-role-definition-name", "false", "--query", "[].{role:roleDefinitionId,condition:condition}")
    if not any(not grant.get("condition") and grant["role"].lower().split("/")[-1] in SENDER_ROLES
               for grant in grants):
        raise Unverified("no unconditional direct or inherited sender role identified")


def template(app, stage):
    # Only this app's EmailVerification template. Do not list tables or blobs.
    storage = ("--account-name", f"niobiumnotifystd{stage}", "--auth-mode", "login")
    row = azure("storage", "entity", "show", *storage, "--table-name", "Template",
                "--partition-key", app, "--row-key", "EmailVerification",
                "--select", "From", "FromName", "Subject", "Blob",
                "--query", "{sender:From,name:FromName,subject:Subject,blob:Blob}")
    if not row:
        raise Unverified("template row not returned")
    for key in ("sender", "name", "subject"):
        value = row.get(key)
        if not isinstance(value, str) or not value.strip() or not value.isprintable():
            raise Unverified("missing or invalid sender, sender name or subject")
    if not re.fullmatch(r"[^@\s<>]+@[^@\s<>]+", row["sender"]) or "VERIFICATIONCODE" in row["subject"].upper():
        raise Unverified("invalid sender or unsafe subject")
    blob = row.get("blob")
    if not isinstance(blob, str) or not all(re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9._-]*", part)
                                            for part in blob.split("/")):
        raise Unverified("missing or unsafe template path")
    limit = 1024 * 1024
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "body"
        azure("storage", "blob", "download", *storage, "--container-name", "templates",
              "--name", f"{app}/{blob}", "--file", str(path), "--no-progress",
              "--start-range", "0", "--end-range", str(limit))
        if path.stat().st_size > limit:
            raise Unverified("template exceeds the inspection limit")
        body = path.read_text(encoding="utf-8-sig")
        if not all(tag in body for tag in ("{{VERIFICATIONCODE}}", "{{VALIDITYMINUTES}}")):
            raise Unverified("missing code or validity placeholder")


def check(label, action):
    try:
        action()
    except Unverified as error:
        print(f"UNVERIFIED {label} ({error})")
    except (AttributeError, KeyError, OSError, TypeError, ValueError):
        print(f"UNVERIFIED {label} (unexpected configuration or Azure response)")
    else:
        print(f"PASS {label}")
        return True
    return False


PROFILE_RESOURCE = "e514f381-77cd-4ce9-ab6c-1a960fc7d9ed"
PROFILE_POLICY = re.compile(r"IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__[0-9]+__(?:CLIENTID|CANREAD|CANWRITE|REQUIREDROLE)")
INVOICING_APPLICATIONS = re.compile(r"INVOICEIDENTITYOPTIONS__APPLICATIONS__[0-9]+")
EXCHANGE_CLIENTS = re.compile(r"IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__[0-9]+")
INVOICING_SETTINGS = {
    "INVOICING_DEPLOYMENT_ENVIRONMENT", "PROFILEOPTIONS__PROFILESERVICEHOST",
    "PROFILEOPTIONS__PROFILEAPPID", "PROFILEOPTIONS__PROFILESERVICEENDPOINT",
    "AZURE_CLIENT_ID", "AZUREWEBJOBSSTORAGE__TABLESERVICEURI", "STORAGETABLEOPTIONS__FULLYQUALIFIEDDOMAINNAME",
    "IDENTITYSERVICEOPTIONS__IDTOKENISSUER", "IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY",
    "IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER", "IDENTITYSERVICEOPTIONS__ACCESSTOKENAUDIENCE",
    "IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT", "INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE",
    "NOTIFICATIONQUEUEOPTIONS__FULLYQUALIFIEDNAMESPACE", "INVOICEMCPOAUTHOPTIONS__ENABLED",
}
IDENTITY_SETTINGS = {
    "AZURE_FUNCTIONS_ENVIRONMENT", "AZUREWEBJOBSSTORAGE__TABLESERVICEURI",
    "STORAGETABLEOPTIONS__FULLYQUALIFIEDDOMAINNAME", "IDENTITYAPIOPTIONS__APPLICATIONID",
    "IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER", "IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY",
}
REQUIRED_PROD_REFERENCES = {
    "BILLINGOPTIONS__INVOICETOKENSECRETSALT", "IDENTITYSERVICEOPTIONS__ACCESSTOKENSECRET",
    "RESENDSERVICEOPTIONS__GLOBALAPIKEY", "STORAGETABLEOPTIONS__KEY",
}
SIGNING_REFERENCE = "INVOICEMCPOAUTHOPTIONS__SIGNINGKEY"


def canonical(name):
    return name.upper().replace(":", "__")


def app_settings(service, stage):
    # Ask for names first, then only the allowlisted non-secret settings. Never
    # return or log signing keys, access-token secret, client digest or store keys.
    target = ("--resource-group", f"rg-niobium-{service}-{stage}",
              "--name", f"niobium{service}-func-{stage}")
    allowed = INVOICING_SETTINGS if service == "invoicing" else IDENTITY_SETTINGS
    patterns = (INVOICING_APPLICATIONS, EXCHANGE_CLIENTS) if service == "invoicing" else (PROFILE_POLICY,)
    names = azure("functionapp", "config", "appsettings", "list", *target, "--query", "[].name")
    selected = [name for name in names if canonical(name) in allowed or
                any(pattern.fullmatch(canonical(name)) for pattern in patterns)]
    # Azure and .NET accept both colon and double-underscore spellings. Do not
    # claim a deterministic configuration if they supply two values.
    if len(set(map(canonical, selected))) != len(selected):
        raise Unverified("ambiguous deployed application settings")
    query = "[?contains(`" + json.dumps(selected) + "`, name)].{name:name,value:value}"
    rows = azure("functionapp", "config", "appsettings", "list", *target, "--query", query)
    if len(rows) != len(selected) or {row["name"] for row in rows} != set(selected):
        raise Unverified("application settings changed during inspection")
    return {canonical(row["name"]): row["value"] for row in rows}


def one_identity(service, stage):
    assigned = azure("functionapp", "identity", "show",
                     "--resource-group", f"rg-niobium-{service}-{stage}",
                     "--name", f"niobium{service}-func-{stage}", "--query", "userAssignedIdentities")
    suffix = (f"/resourcegroups/rg-niobium-{service}-{stage}/providers/microsoft.managedidentity/"
              f"userassignedidentities/niobium{service}-id-{stage}")
    if not isinstance(assigned, dict) or len(assigned) != 1:
        raise Unverified("expected one isolated assigned workload identity")
    key, value = next(iter(assigned.items()))
    if not key.lower().endswith(suffix) or not UUID(value.get("clientId", "")).int:
        raise Unverified("expected same-environment managed identity not attached")
    return str(UUID(value["clientId"]))


def endpoint(value, host, allow_bare=False):
    return isinstance(value, str) and value.lower() in (
        ("https://" + host, "https://" + host + "/", host) if allow_bare else
        ("https://" + host, "https://" + host + "/"))


def table_route(settings, service, stage):
    host = f"niobium{service}std{stage}.table.core.windows.net"
    if not endpoint(settings.get("AZUREWEBJOBSSTORAGE__TABLESERVICEURI"), host):
        raise Unverified("wrong or missing same-environment Functions Table route")
    override = settings.get("STORAGETABLEOPTIONS__FULLYQUALIFIEDDOMAINNAME")
    if override is not None and not endpoint(override, host, allow_bare=True):
        raise Unverified("wrong or invalid SDK Table route override")


def fixture_settings(env):
    try:
        valid = UUID(env.get("READINESS_INVOICE_BILLER", "")).int and re.fullmatch(
            r"[0-9]{1,19}", env.get("READINESS_INVOICE_ID", "")) and 0 < int(
            env["READINESS_INVOICE_ID"]) <= 9223372036854775807
    except (ValueError, TypeError, AttributeError):
        valid = False
    if not valid:
        raise Unverified("missing or invalid designated reference invoice settings")
    # The existing deployment tests verify the fixture itself. No invoice read here.


def deployed_settings(config, stage, settings):
    expected = deployment_identity.user_settings(config)
    expected = {name.removeprefix("APPSETTING_"): value for name, value in expected.items()
                if name != "APPSETTING_BILLINGOPTIONS__GETINVOICEENDPOINT"}
    expected.update(INVOICING_DEPLOYMENT_ENVIRONMENT=stage, PROFILEOPTIONS__PROFILEAPPID=PROFILE_RESOURCE,
                    PROFILEOPTIONS__PROFILESERVICEHOST="https://" + (
                        "test.api.identity.niobium.co.nz" if stage == "test" else "api.identity.niobium.co.nz"),
                    IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER=f"Niobium.Invoicing.Server.{stage.title()}",
                    IDENTITYSERVICEOPTIONS__ACCESSTOKENAUDIENCE=f"Niobium.Invoicing.Client.{stage.title()}",
                    NOTIFICATIONQUEUEOPTIONS__FULLYQUALIFIEDNAMESPACE=f"niobiumnotify-sb-{stage}.servicebus.windows.net")
    bad = [name for name, value in expected.items()
           if name != "IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY" and settings.get(name) != value]
    if public_key(settings) != public_key({"IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY": config["IDENTITY_ASSERTION_PUBLIC_KEY"]}):
        bad.append("IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY")
    if bad:
        # Report only setting names, never their configured values (even malformed values).
        raise Unverified("effective settings differ: " + ", ".join(sorted(bad)))
    for name in settings:
        if (INVOICING_APPLICATIONS.fullmatch(name) or EXCHANGE_CLIENTS.fullmatch(name) or
                name in ("IDENTITYSERVICEOPTIONS__ACCESSTOKENENDPOINT", "INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE")) and name not in expected:
            raise Unverified("retired logical application or exchange settings remain")
    if settings.get("PROFILEOPTIONS__PROFILESERVICEENDPOINT", "profile").strip("/") != "profile":
        raise Unverified("unexpected Profile route")
    table_route(settings, "invoicing", stage)


def provider_profile(stage, caller, settings, inv_settings):
    if settings.get("AZURE_FUNCTIONS_ENVIRONMENT", stage).lower() not in (stage, "production", "development"):
        raise Unverified("Identity environment stamp differs")
    table_route(settings, "identity", stage)
    if settings.get("IDENTITYAPIOPTIONS__APPLICATIONID") != PROFILE_RESOURCE:
        raise Unverified("Identity Profile resource application differs")
    if inv_settings.get("AZURE_CLIENT_ID", caller).lower() != caller:
        raise Unverified("wrong selected Invoicing workload client")
    clients = {}
    for name, value in settings.items():
        if PROFILE_POLICY.fullmatch(name):
            _, index, field = name.rsplit("__", 2)
            clients.setdefault(index, {})[field] = value
    matching = [client for client in clients.values() if client.get("CLIENTID", "").lower() == caller]
    if len(matching) != 1:
        raise Unverified("missing or ambiguous same-tier Profile workload grant")
    grant = matching[0]
    if grant.get("CANREAD") != "true" or grant.get("CANWRITE") != "true":
        raise Unverified("Profile workload grant lacks read or write")
    if grant.get("REQUIREDROLE"):
        raise Unverified("additional Entra role required; check provider role assignment with Identity owner")


def public_key(settings):
    value = settings.get("IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY", "")
    if not isinstance(value, str):
        raise Unverified("Identity public key configuration invalid")
    if value.startswith("@Microsoft.KeyVault("):
        # We check its resolved reference separately, never fetch key vault secrets.
        return None
    match = re.fullmatch(r"-----BEGIN PUBLIC KEY-----\s*([A-Za-z0-9+/=\r\n]+)\s*-----END PUBLIC KEY-----",
                         value.strip())
    if not match:
        raise Unverified("Identity public key format invalid")
    return "".join(match.group(1).split())


def provider_assertion(config, settings, inv_settings):
    # Niobium's RSA assertion builder uses AccessTokenIssuer, default niobium.platform.
    if settings.get("IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER", "niobium.platform") != config.get("IDENTITY_ASSERTION_ISSUER"):
        raise Unverified("Identity's assertion issuer differs")
    expected = public_key(inv_settings)
    actual = public_key(settings)
    if actual is None:
        print("INFO provider key is a Key Vault reference; issuer and reference health are checked, not private-key proof")
        return
    if expected is None or actual != expected:
        raise Unverified("provider public key differs from deployed verifier")


def key_vault_references(service, stage, required):
    # ARM only, no Key Vault secret retrieval. The list API provides setting
    # identifier, vault and resolve status; avoid secret/version/details fields.
    subscription = azure("account", "show", "--query", "id")
    if not UUID(subscription).int:
        raise Unverified("invalid selected subscription")
    site = (f"/subscriptions/{subscription}/resourceGroups/rg-niobium-{service}-{stage}"
            f"/providers/Microsoft.Web/sites/niobium{service}-func-{stage}")
    prefix = site + "/config/configreferences/appsettings/"
    url = "https://management.azure.com" + prefix.rstrip("/") + "?api-version=2024-11-01"
    result = azure("rest", "--method", "GET", "--url", url,
                   "--query", "{next:nextLink,rows:value[].{id:id,vault:properties.vaultName,status:properties.status}}")
    if result.get("next") or not isinstance(result.get("rows"), list):
        raise Unverified("incomplete Key Vault reference metadata")
    references = {}
    for item in result["rows"]:
        if not item["id"].lower().startswith(prefix.lower()):
            raise Unverified("unexpected reference target")
        name = canonical(item["id"][len(prefix):])
        if name in references:
            raise Unverified("ambiguous Key Vault reference")
        references[name] = item
    if missing := set(required) - references.keys():
        raise Unverified("missing required Key Vault reference(s): " + ", ".join(sorted(missing)))
    if any(item.get("vault") != f"niobium{service}-kv-{stage}" or item.get("status") != "Resolved"
           for item in references.values()):
        raise Unverified("one or more Key Vault references are unresolved or outside this tier")


def main(env):
    stage = env.get("READINESS_ENVIRONMENT", "")
    if stage not in deployment_identity.HOSTS:
        print("UNVERIFIED select TEST or PROD")
        return 1
    expected_commit = env.get("READINESS_EXPECTED_COMMIT", "")
    if expected_commit and not re.fullmatch(r"[0-9a-f]{40}", expected_commit):
        print("UNVERIFIED expected deployment revision")
        return 1
    print(f"Read-only environment readiness: {stage.upper()}")
    observed = deployment_identity.deployed_identity(stage)
    if observed is None:
        print("UNVERIFIED canonical Invoicing health and commit")
    else:
        print(f"Observed deployment: {observed[1]} (wire v{observed[0]})")
    ready = observed is not None and (not expected_commit or observed[1].lower() == expected_commit)
    if observed and not ready:
        print("UNVERIFIED deployment has changed since the triggering release")

    # Validate the same registration inputs as delivery, separately from live
    # MCP scopes/credentials. No OAuth secret or fixture credential is read.
    config = dict(env, AZURE_ENV_NAME=stage, CUSTOM_DOMAIN_NAME=deployment_identity.HOSTS[stage],
                  MCP_OAUTH_ACCESS="disabled", MCP_OAUTH_WORKFLOW_PERMISSIONS="")
    configured = True
    for key in ("IDENTITY_APPLICATION_ID", "IDENTITY_ASSERTION_ISSUER", "IDENTITY_ASSERTION_PUBLIC_KEY"):
        if not config.get(key):
            print(f"UNVERIFIED {key} is missing")
            configured = False
    try:
        deployment_identity.user_settings(config)
    except SystemExit as error:
        print(f"UNVERIFIED registration inputs ({error})")
        configured = False
    if configured:
        print("PASS registration input format")
        print("Application exchange inputs configured" if config.get("IDENTITY_EXCHANGE_CLIENT_ID")
              else "Application exchange disabled (both inputs absent)")
    ready &= configured
    ready &= check("reference invoice fixture settings", lambda: fixture_settings(env))
    # Use isolated phase checks so one permission-denied response does not hide
    # the other independent dependencies.
    state = {}
    ready &= check("Invoicing effective configuration metadata",
                   lambda: state.update(inv=app_settings("invoicing", stage)))
    ready &= check("Identity effective configuration metadata",
                   lambda: state.update(identity=app_settings("identity", stage)))
    ready &= check("Invoicing workload identity metadata",
                   lambda: state.update(caller=one_identity("invoicing", stage)))
    if "inv" in state and configured:
        ready &= check("Invoicing registered application, issuer, resource and same-tier route",
                       lambda: deployed_settings(config, stage, state["inv"]))
    if {"inv", "identity", "caller"} <= state.keys():
        ready &= check("Identity Profile same-tier storage, resource and caller policy", lambda: provider_profile(
            stage, state["caller"], state["identity"], state["inv"]))
        ready &= check("Identity assertion issuer and configured public key or reference", lambda: provider_assertion(
            config, state["identity"], state["inv"]))
    required = set(REQUIRED_PROD_REFERENCES if stage == "prod" else ())
    if state.get("inv", {}).get("INVOICEMCPOAUTHOPTIONS__ENABLED") == "true":
        required.add(SIGNING_REFERENCE)
    ready &= check("Invoicing Key Vault reference status", lambda: key_vault_references("invoicing", stage, required))
    ready &= check("Identity Key Vault reference status", lambda: key_vault_references(
        "identity", stage, {"IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEY"} | ({"IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY"} if stage == "test" else set())))
    ready &= check("Identity sender role on Notification queue", lambda: sender_access(stage))
    apps = [config.get("IDENTITY_APPLICATION_ID", "")]
    if config.get("IDENTITY_ADDITIONAL_APPLICATION_IDS"):
        apps.extend(value.strip() for value in config["IDENTITY_ADDITIONAL_APPLICATION_IDS"].split(","))
    for index, app in enumerate(apps, 1):
        if not re.fullmatch(r"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}", app) or not UUID(app).int:
            print(f"UNVERIFIED EmailVerification for app {index} (invalid application ID)")
            ready = False
            continue
        ready &= check(f"EmailVerification for app {index}", lambda: template(app.lower(), stage))
    if observed is None or deployment_identity.deployed_identity(stage) != observed:
        print("UNVERIFIED running deployment changed or was unreachable during inspection")
        ready = False
    return 0 if ready else 1


if __name__ == "__main__":
    raise SystemExit(main(os.environ))
