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
from uuid import UUID

HOSTS = {"test": "test.api.invoicing.niobium.co.nz", "prod": "api.invoicing.niobium.co.nz"}
READ = "invoicing.mcp.read"
SCOPES = {"read": READ, "read-draft": READ + " invoicing.mcp.draft"}
KEY_NAME = "INVOICEMCPOAUTHOPTIONS--SIGNINGKEY"


def require(name, valid):
    if not valid:
        raise SystemExit("Missing or invalid " + name + ".")


def access(env):
    mode = env.get("MCP_OAUTH_ACCESS") or "disabled"
    require("MCP_OAUTH_ACCESS", mode == "disabled" or mode in SCOPES)
    return mode


def user_settings(env):
    stage = env["AZURE_ENV_NAME"]
    require("CUSTOM_DOMAIN_NAME", stage in HOSTS and env["CUSTOM_DOMAIN_NAME"] == HOSTS[stage])
    mode = access(env)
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
        require("IDENTITY_APPLICATION_ID", not env.get("IDENTITY_ADDITIONAL_APPLICATION_IDS") and not env.get("EMAIL_REGISTRATION_APP_IDS"))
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
    registration = env.get("EMAIL_REGISTRATION_APP_IDS", "")
    enabled = [value.strip().lower() for value in registration.split(",")] if registration else []
    require("EMAIL_REGISTRATION_APP_IDS", len(set(enabled)) == len(enabled) and set(enabled).issubset(seen))
    if stage == "test":
        # Test evidence requires fresh accounts in two separately registered applications.
        require("IDENTITY_ADDITIONAL_APPLICATION_IDS", len(apps) >= 2)
        require("EMAIL_REGISTRATION_APP_IDS", all(app.lower() in enabled for app in apps[:2]))
    for index, app in enumerate(enabled):
        settings[f"APPSETTING_INVOICEIDENTITYOPTIONS__SELFREGISTRATIONAPPS__{index}"] = app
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
    if mode == "disabled":
        return {}
    require("MCP client digest", re.fullmatch("[a-f0-9]{64}", client_digest))
    stage = env["AZURE_ENV_NAME"]
    origin = "https://" + HOSTS[stage]
    require("OAuth signing key reference", re.fullmatch(
        rf"https://niobiuminvoicing-kv-{stage}\.vault\.azure\.net/secrets/{KEY_NAME}/[a-fA-F0-9]{{32}}",
        key_reference, re.IGNORECASE))
    prefix = "APPSETTING_INVOICEMCPOAUTHOPTIONS__"
    options = {"ENABLED": "true", "ISSUER": origin, "RESOURCE": origin + "/mcp",
               "MAXIMUMSTARTSPERMINUTE": "16", "SIGNINGKEY": f"@Microsoft.KeyVault(SecretUri={key_reference})",
               "CLIENTS__0__CLIENTID": env["MCP_OAUTH_CLIENT_ID"], "CLIENTS__0__TYPE": "Confidential",
               "CLIENTS__0__REDIRECTURIS__0": env["MCP_OAUTH_CALLBACK"],
               "CLIENTS__0__CLIENTSECRETSHA256": client_digest, "CLIENTS__0__ALLOWEDSCOPES": SCOPES[mode]}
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


def prepare(env):
    user_settings(env)
    if access(env) == "disabled":
        return "", ""
    hashed = digest(env)
    reference = signing_reference(env)
    oauth_settings(env, hashed, reference)
    return hashed, reference


def publish(env):
    settings = user_settings(env)
    if env["AZURE_ENV_NAME"] == "prod":
        hashed, reference = prepare(env)
    else:
        require("reviewed TEST policy", env.get("REVIEWED_OAUTH_ACCESS") == access(env))
        hashed, reference = env.get("REVIEWED_CLIENT_DIGEST", ""), env.get("REVIEWED_KEY_REFERENCE", "")
    settings.update(oauth_settings(env, hashed, reference))
    environment = {name: value for name, value in env.items() if not name.startswith(("MCP_OAUTH_", "REVIEWED_", "TEST_"))}
    for command in (["package"], ["provision", "--no-state"], ["deploy"]):
        subprocess.run(["azd", *command, "--no-prompt"], check=True, env=environment | settings)


if __name__ == "__main__":
    if sys.argv[1:] == ["prepare-test"] and os.environ["AZURE_ENV_NAME"] == "test":
        hashed, reference = prepare(os.environ)
        with open(os.environ["GITHUB_OUTPUT"], "a") as outputs:
            outputs.write(f"access={access(os.environ)}\ndigest={hashed}\nreference={reference}\n")
    elif sys.argv[1:] == ["publish"]:
        publish(os.environ)
    else:
        raise SystemExit("Expected prepare-test or publish.")
