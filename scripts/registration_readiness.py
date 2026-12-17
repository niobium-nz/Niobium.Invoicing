"""Check Invoicing's production sign-up prerequisites without signing in or sending mail."""
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path
from uuid import UUID

import deployment_identity

NAMESPACE = "niobiumnotify-sb-prod"
STORE = "niobiumnotifystdprod"
IDENTITY_GROUP = "rg-niobium-identity-prod"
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


def sender_access():
    assigned = azure("functionapp", "identity", "show", "--resource-group", IDENTITY_GROUP,
                     "--name", "niobiumidentity-func-prod", "--query", "userAssignedIdentities")
    suffix = f"/resourcegroups/{IDENTITY_GROUP}/providers/microsoft.managedidentity/userassignedidentities/niobiumidentity-id-prod"
    users = [v.get("principalId") for k, v in (assigned or {}).items() if k.lower().endswith(suffix)]
    if len(users) != 1 or not users[0] or not UUID(users[0]).int:
        raise Unverified("expected managed identity not attached")
    principal = str(UUID(users[0]))
    namespaces = azure("servicebus", "namespace", "list", "--query", f"[?name=='{NAMESPACE}'].id")
    if not namespaces or len(namespaces) != 1:
        raise Unverified("Notification namespace not found or not visible")
    match = re.fullmatch(r"/subscriptions/[^/]+/resourceGroups/([^/]+)/providers/Microsoft.ServiceBus/namespaces/"
                         + NAMESPACE, namespaces[0], re.IGNORECASE)
    if not match:
        raise Unverified("unexpected namespace identifier")
    queue = azure("servicebus", "queue", "show", "--resource-group", match[1],
                  "--namespace-name", NAMESPACE, "--name", "notifycommand", "--query", "{id:id,status:status}")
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


def template(app):
    # Only this app's EmailVerification template. Do not list tables or blobs.
    storage = ("--account-name", STORE, "--auth-mode", "login")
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


def main(env):
    # Validate the same registration inputs as deployment, independently of
    # customer OAuth activation and the production invoice verification fixture.
    config = dict(env, AZURE_ENV_NAME="prod", CUSTOM_DOMAIN_NAME=deployment_identity.HOSTS["prod"],
                  MCP_OAUTH_ACCESS="disabled")
    ready = True
    for key in ("IDENTITY_APPLICATION_ID", "IDENTITY_ASSERTION_ISSUER", "IDENTITY_ASSERTION_PUBLIC_KEY"):
        if not config.get(key):
            print(f"UNVERIFIED {key} is missing")
            ready = False
    try:
        deployment_identity.user_settings(config)
    except SystemExit as error:
        # user_settings reports only the fixed name of an invalid setting.
        print(f"UNVERIFIED registration inputs ({error})")
        ready = False
    else:
        if ready:
            print("PASS registration input format")
        if config.get("IDENTITY_EXCHANGE_CLIENT_ID"):
            print("Application exchange inputs configured")
        else:
            print("Application exchange disabled (both inputs absent)")

    ready &= check("Identity sender role on Notification queue", sender_access)
    apps = [config.get("IDENTITY_APPLICATION_ID", "")]
    if config.get("IDENTITY_ADDITIONAL_APPLICATION_IDS"):
        apps.extend(value.strip() for value in config["IDENTITY_ADDITIONAL_APPLICATION_IDS"].split(","))
    for index, app in enumerate(apps, 1):
        if not re.fullmatch(r"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}", app) or not UUID(app).int:
            print(f"UNVERIFIED EmailVerification for app {index} (invalid application ID)")
            ready = False
            continue
        ready &= check(f"EmailVerification for app {index}", lambda: template(app.lower()))
    return 0 if ready else 1


if __name__ == "__main__":
    raise SystemExit(main(os.environ))
