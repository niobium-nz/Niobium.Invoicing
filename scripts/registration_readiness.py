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


def expected_identity_types(metadata):
    # The reviewed Bicep enables the system-assigned identity plus precisely
    # one tier-specific UAI. ARM proves attachment, not which credential
    # selected a token when no explicit client selector is configured.
    types = {value.strip() for value in metadata.get("type", "").split(",")}
    return types == {"SystemAssigned", "UserAssigned"} and bool(UUID(metadata.get("systemPrincipal", "")).int)


def sender_access(stage, subscription, identity_settings):
    if stage != "prod":
        raise Unverified("Notification sender applies only to PROD Identity")
    identity_group = f"rg-niobium-identity-{stage}"
    namespace = f"niobiumnotify-sb-{stage}"
    metadata = azure("functionapp", "identity", "show", "--resource-group", identity_group,
                     "--name", f"niobiumidentity-func-{stage}", "--query", "{type:type,systemPrincipal:principalId,assigned:userAssignedIdentities}")
    assigned = metadata.get("assigned")
    expected_id = (f"/subscriptions/{subscription}/resourceGroups/{identity_group}/providers/"
                   f"Microsoft.ManagedIdentity/userAssignedIdentities/niobiumidentity-id-{stage}").lower()
    users = [v for k, v in (assigned or {}).items() if k.lower() == expected_id]
    if not expected_identity_types(metadata) or len(assigned or {}) != 1 or len(users) != 1:
        raise Unverified("expected managed identity not attached")
    user = users[0]
    if not UUID(user.get("principalId", "")).int or not UUID(user.get("clientId", "")).int:
        raise Unverified("expected managed identity not attached")
    try:
        selection = UUID(identity_settings.get("AZUREWEBJOBSSTORAGE__CLIENTID", ""))
    except (TypeError, ValueError, AttributeError):
        raise Unverified("Identity email sender client selector is missing or invalid") from None
    if selection != UUID(user["clientId"]):
        raise Unverified("Identity email sender client selector differs from attached identity")
    principal = str(UUID(user["principalId"]))
    group = f"rg-niobium-notify-{stage}"
    target = f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.ServiceBus/namespaces/{namespace}/queues/notifycommand"
    queue = azure("servicebus", "queue", "show", "--resource-group", group,
                  "--namespace-name", namespace, "--name", "notifycommand", "--query", "{id:id,status:status}")
    if queue["id"].lower() != target.lower():
        raise Unverified("unexpected same-tier Notification queue identifier")
    if queue["status"] not in ("Active", "ReceiveDisabled"):
        raise Unverified("queue not accepting sends")
    # Query ARM only. No principal name resolution, data-plane client or test send.
    grants = azure("role", "assignment", "list", "--scope", queue["id"], "--include-inherited",
                   "--assignee-object-id", principal, "--fill-principal-name", "false",
                   "--fill-role-definition-name", "false", "--query", "[].{role:roleDefinitionId,condition:condition}")
    if not any(not grant.get("condition") and grant["role"].lower().split("/")[-1] in SENDER_ROLES
               for grant in grants):
        raise Unverified("no unconditional direct or inherited sender role identified")


def notification_store(stage, subscription):
    if stage != "prod":
        raise Unverified("Notification template lookup applies only to PROD Identity")
    group = f"rg-niobium-notify-{stage}"
    account = f"niobiumnotifystd{stage}"
    metadata = azure("storage", "account", "show", "--resource-group", group, "--name", account,
                     "--query", "{id:id,table:primaryEndpoints.table,blob:primaryEndpoints.blob}")
    expected = (f"/subscriptions/{subscription}/resourceGroups/{group}/providers/"
                f"Microsoft.Storage/storageAccounts/{account}")
    if (metadata["id"].lower() != expected.lower() or
            not endpoint(metadata["table"], account+".table.core.windows.net") or
            not endpoint(metadata["blob"], account+".blob.core.windows.net")):
        raise Unverified("wrong same-tier Notification storage account or endpoint")


def template(app, stage):
    # Only this app's EmailVerification template after same-tier ARM binding.
    # TEST Identity uses Login inspection and never calls Notification.
    if stage != "prod":
        raise Unverified("TEST does not use an email template")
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
OAUTH_CLIENT_NAMES = re.compile(r"INVOICEMCPOAUTHOPTIONS__CLIENTS__[0-9]+__(?:CLIENTID|TYPE|CLIENTSECRETSHA256|ALLOWEDSCOPES|REDIRECTURIS__[0-9]+)")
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
    "AZURE_FUNCTIONS_ENVIRONMENT", "AZUREWEBJOBSSTORAGE__TABLESERVICEURI", "AZUREWEBJOBSSTORAGE__CLIENTID",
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


def selected_subscription(env):
    try:
        expected_sub = UUID(env.get("READINESS_SUBSCRIPTION_ID", ""))
        expected_tenant = UUID(env.get("READINESS_TENANT_ID", ""))
    except (TypeError, ValueError, AttributeError):
        raise Unverified("missing or invalid expected Azure subscription or tenant") from None
    value = azure("account", "show", "--query", "{id:id,tenant:tenantId}")
    if not expected_sub.int or not expected_tenant.int or UUID(value["id"]) != expected_sub or UUID(value["tenant"]) != expected_tenant:
        raise Unverified("Azure login subscription or tenant differs from selected environment")
    return str(expected_sub)


def arm_site_and_store(service, stage, subscription):
    group = f"rg-niobium-{service}-{stage}"
    name = f"niobium{service}-func-{stage}"
    site_id = f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.Web/sites/{name}"
    # The functionapp CLI command can project hostNames as null. The ARM
    # Microsoft.Web/sites GET has the authoritative properties.hostNames array.
    site = azure("resource", "show", "--ids", site_id, "--api-version", "2024-11-01",
                 "--query", "{id:id,hosts:properties.hostNames}")
    current = ("test." if stage == "test" else "") + f"api.{service}.niobium.co.nz"
    opposite = ("test." if stage == "prod" else "") + f"api.{service}.niobium.co.nz"
    if not isinstance(site, dict) or not isinstance(site.get("id"), str):
        raise Unverified("unexpected ARM site identifier shape")
    hosts = site.get("hosts")
    if not isinstance(hosts, list) or not hosts or not all(isinstance(host, str) and host for host in hosts):
        raise Unverified("unexpected ARM site hostname array shape")
    normalized = {host.lower() for host in hosts}
    if site["id"].lower() != site_id.lower() or current not in normalized or opposite in normalized:
        raise Unverified("wrong Azure Function resource or canonical hostname binding")
    account = f"niobium{service}std{stage}"
    storage = azure("storage", "account", "show", "--resource-group", group, "--name", account,
                    "--query", "{id:id,table:primaryEndpoints.table}")
    storage_id = f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.Storage/storageAccounts/{account}"
    if not isinstance(storage, dict) or not isinstance(storage.get("id"), str):
        raise Unverified("unexpected ARM storage account identifier shape")
    if storage["id"].lower() != storage_id.lower() or not endpoint(storage.get("table"), account+".table.core.windows.net"):
        raise Unverified("wrong same-tier data storage account or Table endpoint")


def app_settings(service, stage):
    # ARM list-appsettings returns the full configuration to Azure CLI before
    # its local JMESPath projection. Neither this script nor the report receives
    # signing keys, access-token secret, client digest or store keys. The
    # request is a read operation under the existing deployment identity,
    # not a metadata-only API or a read-only Azure credential.
    target = ("--resource-group", f"rg-niobium-{service}-{stage}",
              "--name", f"niobium{service}-func-{stage}")
    allowed = INVOICING_SETTINGS if service == "invoicing" else IDENTITY_SETTINGS
    patterns = (INVOICING_APPLICATIONS, EXCHANGE_CLIENTS) if service == "invoicing" else (PROFILE_POLICY,)
    names = azure("functionapp", "config", "appsettings", "list", *target, "--query", "[].name")
    if service == "identity" and any(
            canonical(name).startswith(("IDENTITYAPIOPTIONS__PROFILEWORKLOADCLIENTS__", "IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__"))
            and not PROFILE_POLICY.fullmatch(canonical(name)) for name in names):
        raise Unverified("retired or unknown Identity Profile policy setting")
    if service == "invoicing":
        owned = [canonical(name) for name in names if canonical(name).startswith((
            "INVOICEIDENTITYOPTIONS__", "INVOICEIDENTITYBINDINGOPTIONS__",
            "IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__", "INVOICEMCPOAUTHOPTIONS__CLIENTS__"))]
        if len(set(owned)) != len(owned) or any(not (
            INVOICING_APPLICATIONS.fullmatch(name) or EXCHANGE_CLIENTS.fullmatch(name) or
            OAUTH_CLIENT_NAMES.fullmatch(name) or name == "INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE") for name in owned):
            raise Unverified("retired, ambiguous or unknown owned authorization setting name")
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


def one_identity(service, stage, subscription):
    metadata = azure("functionapp", "identity", "show",
                     "--resource-group", f"rg-niobium-{service}-{stage}",
                     "--name", f"niobium{service}-func-{stage}", "--query", "{type:type,systemPrincipal:principalId,assigned:userAssignedIdentities}")
    if not expected_identity_types(metadata):
        raise Unverified("unexpected managed identity types")
    assigned = metadata.get("assigned")
    expected_id = (f"/subscriptions/{subscription}/resourceGroups/rg-niobium-{service}-{stage}/providers/"
                   f"Microsoft.ManagedIdentity/userAssignedIdentities/niobium{service}-id-{stage}").lower()
    if not isinstance(assigned, dict) or len(assigned) != 1:
        raise Unverified("expected one isolated assigned workload identity")
    key, value = next(iter(assigned.items()))
    if key.lower() != expected_id or not UUID(value.get("clientId", "")).int:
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
    # Public workflow provides only a fixed presence flag. The already trusted
    # deployed integration proves the actual fixture identity and read token.
    if env.get("READINESS_FIXTURE_CONFIGURED") != "true":
        raise Unverified("designated reference invoice settings absent")


def ci_registration_flags(env, stage):
    required = ("READINESS_APPLICATION_CONFIGURED", "READINESS_ISSUER_CONFIGURED", "READINESS_PUBLIC_KEY_CONFIGURED")
    optional = ("READINESS_ADDITIONAL_CONFIGURED", "READINESS_EXCHANGE_CLIENT_CONFIGURED", "READINESS_EXCHANGE_RESOURCE_CONFIGURED")
    if any(env.get(name) != "true" for name in required):
        raise Unverified("one or more required registration input presence flags are false")
    if any(env.get(name) not in ("true", "false") for name in optional):
        raise Unverified("optional registration input presence flags unavailable")
    client, resource = (env[name] == "true" for name in optional[1:])
    if client != resource or (stage == "test" and not client):
        raise Unverified("application exchange input presence is incomplete")


def actual_registration(stage, settings, env):
    # The deployed publisher already verifies the exact projected groups/exchange
    # policy. This diagnostic sees only the *current* settings privately through
    # ARM; it never exports CI variable values or claims exact CI equality.
    app_keys = [name for name in settings if INVOICING_APPLICATIONS.fullmatch(name)]
    if not app_keys or set(app_keys) != {f"INVOICEIDENTITYOPTIONS__APPLICATIONS__{i}" for i in range(len(app_keys))}:
        raise Unverified("missing or noncontiguous deployed application list")
    apps = [settings[f"INVOICEIDENTITYOPTIONS__APPLICATIONS__{i}"] for i in range(len(app_keys))]
    clients = [name for name in settings if EXCHANGE_CLIENTS.fullmatch(name)]
    if clients not in ([], ["IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__0"]):
        raise Unverified("unexpected deployed exchange client list")
    config = dict(AZURE_ENV_NAME=stage, CUSTOM_DOMAIN_NAME=deployment_identity.HOSTS[stage],
                  MCP_OAUTH_ACCESS="disabled", MCP_OAUTH_WORKFLOW_PERMISSIONS="",
                  IDENTITY_APPLICATION_ID=apps[0], IDENTITY_ADDITIONAL_APPLICATION_IDS=",".join(apps[1:]),
                  IDENTITY_ASSERTION_ISSUER=settings.get("IDENTITYSERVICEOPTIONS__IDTOKENISSUER", ""),
                  IDENTITY_ASSERTION_PUBLIC_KEY=settings.get("IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY", ""),
                  IDENTITY_EXCHANGE_CLIENT_ID=settings.get("IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__0", ""),
                  IDENTITY_EXCHANGE_RESOURCE=settings.get("INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE", ""))
    try:
        deployment_identity.user_settings(config)
    except SystemExit:
        raise Unverified("deployed registration value format or policy is invalid") from None
    if (bool(apps[1:]) != (env.get("READINESS_ADDITIONAL_CONFIGURED") == "true") or
            bool(config["IDENTITY_EXCHANGE_CLIENT_ID"]) != (env.get("READINESS_EXCHANGE_CLIENT_CONFIGURED") == "true") or
            bool(config["IDENTITY_EXCHANGE_RESOURCE"]) != (env.get("READINESS_EXCHANGE_RESOURCE_CONFIGURED") == "true")):
        raise Unverified("deployed optional registration presence differs from CI configuration flags")
    deployed_settings(config, stage, settings)
    return config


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
    # Production/Development are standard Functions labels in both tiers.
    # Only an explicit TEST or PROD stamp denotes a tier; ARM site/hostname/
    # storage and the provider's same-environment runtime guard are authoritative.
    declared = settings.get("AZURE_FUNCTIONS_ENVIRONMENT", "").lower()
    if declared in ("test", "prod") and declared != stage:
        raise Unverified("Identity environment stamp differs")
    table_route(settings, "identity", stage)
    if settings.get("IDENTITYAPIOPTIONS__APPLICATIONID") != PROFILE_RESOURCE:
        raise Unverified("Identity Profile resource application differs")
    selection = inv_settings.get("AZURE_CLIENT_ID")
    if (stage == "test" and not selection) or (selection is not None and selection.lower() != caller):
        raise Unverified("missing or wrong selected Invoicing workload client")
    if selection is None:
        # PROD's reviewed Bicep intentionally preserves current identity selection.
        print("INFO PROD has both managed identity types with no explicit client selector; actual token caller is UNVERIFIED by ARM metadata")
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
        print("INFO provider key is a Key Vault reference; equality of the underlying key is UNVERIFIED by metadata")
        return
    if expected is None or actual != expected:
        raise Unverified("provider public key differs from deployed verifier")


def key_vault_references(service, stage, required, subscription):
    # ARM only, no Key Vault secret retrieval. The list API provides setting
    # identifier, vault and resolve status; avoid secret/version/details fields.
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
    target = {}
    if not check("expected Azure login tenant and subscription", lambda: target.update(subscription=selected_subscription(env))):
        return 1
    subscription = target["subscription"]
    observed = deployment_identity.deployed_identity(stage)
    if observed is None:
        print("UNVERIFIED canonical Invoicing health and commit")
    else:
        print(f"Observed deployment: {observed[1]} (wire v{observed[0]})")
    ready = observed is not None and (not expected_commit or observed[1].lower() == expected_commit)
    if observed and not ready:
        print("UNVERIFIED deployment has changed since the triggering release")

    ready &= check("CI registration input presence (not exact value equality)", lambda: ci_registration_flags(env, stage))
    ready &= check("reference invoice fixture presence (not coordinates)", lambda: fixture_settings(env))
    print("INFO exact projected groups/exchange value readback belongs to authenticated deployment; a subsequent CI variable edit is not verified by this structural check")
    state = {}
    for service in ("invoicing", "identity"):
        verified = check(f"{service.title()} ARM site, canonical host and Table account",
                         lambda: arm_site_and_store(service, stage, subscription))
        ready &= verified
        if verified:
            field = "inv" if service == "invoicing" else "identity"
            ready &= check(f"{service.title()} effective configuration metadata",
                           lambda: state.update({field: app_settings(service, stage)}))
    if "inv" in state:
        ready &= check("Invoicing workload identity metadata",
                       lambda: state.update(caller=one_identity("invoicing", stage, subscription)))
        ready &= check("deployed Invoicing registration format and same-tier route (not CI value equality)",
                       lambda: state.update(config=actual_registration(stage, state["inv"], env)))
    if {"inv", "identity", "caller"} <= state.keys():
        ready &= check("Identity Profile same-tier storage, resource and caller policy", lambda: provider_profile(
            stage, state["caller"], state["identity"], state["inv"]))
    if {"inv", "identity", "config"} <= state.keys():
        ready &= check("deployed Identity assertion issuer and configured public key or reference", lambda: provider_assertion(
            state["config"], state["identity"], state["inv"]))
    required = set(REQUIRED_PROD_REFERENCES if stage == "prod" else ())
    oauth = state.get("inv", {}).get("INVOICEMCPOAUTHOPTIONS__ENABLED")
    if not isinstance(oauth, str) or oauth.lower() not in ("true", "false"):
        print("UNVERIFIED effective MCP OAuth enable state")
        ready = False
    elif oauth.lower() == "true":
        required.add(SIGNING_REFERENCE)
    ready &= check("Invoicing Key Vault reference status", lambda: key_vault_references("invoicing", stage, required, subscription))
    identity_required = {"IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEY"}
    if stage == "prod":
        identity_required.add("IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEYPASSCODE")
    if stage == "test" or str(state.get("identity", {}).get("IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY", "")).startswith("@Microsoft.KeyVault("):
        identity_required.add("IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY")
    ready &= check("Identity Key Vault reference status", lambda: key_vault_references("identity", stage, identity_required, subscription))
    if stage == "test":
        print("N/A TEST Identity uses synthetic Login inspection, not Notification sender or EmailVerification templates.")
    else:
        if "identity" in state:
            ready &= check("Identity selected sender role on PROD Notification queue",
                           lambda: sender_access(stage, subscription, state["identity"]))
        else:
            ready = False
        storage_verified = check("PROD Notification ARM account and canonical Table/Blob endpoints",
                                 lambda: notification_store(stage, subscription))
        ready &= storage_verified
        if storage_verified and "config" in state:
            config = state["config"]
            apps = [config["IDENTITY_APPLICATION_ID"]]
            if config["IDENTITY_ADDITIONAL_APPLICATION_IDS"]:
                apps.extend(config["IDENTITY_ADDITIONAL_APPLICATION_IDS"].split(","))
            for index, app in enumerate(apps, 1):
                ready &= check(f"EmailVerification for app {index}", lambda: template(app.lower(), stage))
    if observed is None or deployment_identity.deployed_identity(stage) != observed:
        print("UNVERIFIED running deployment changed or was unreachable during inspection")
        ready = False
    return 0 if ready else 1


if __name__ == "__main__":
    raise SystemExit(main(os.environ))
