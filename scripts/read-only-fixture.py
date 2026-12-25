"""Resolve only the designated existing PROD fixture, then run the unchanged five HTTP checks."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from uuid import UUID

ORIGIN = "https://api.invoicing.niobium.co.nz"
ACCOUNT = "niobiuminvoicingstdprod"


class FixtureUnavailable(Exception):
    """Only fixed, sanitized diagnostic categories reach the workflow."""


def coordinates(env):
    if env.get("READONLY_API_URL") != ORIGIN:
        raise FixtureUnavailable("wrong production origin")
    try:
        biller = UUID(env.get("READONLY_INVOICE_BILLER_ID", ""))
        value = env.get("READONLY_INVOICE_ID", "")
        if not biller.int or not re.fullmatch(r"[0-9]{1,19}", value):
            raise ValueError()
        invoice = int(value)
        if not 0 < invoice <= 9223372036854775807:
            raise ValueError()
    except (TypeError, ValueError):
        raise FixtureUnavailable("invalid designated fixture identifier") from None
    if not re.fullmatch(r"[a-f0-9]{40}", env.get("READONLY_EXPECTED_COMMIT", "")):
        raise FixtureUnavailable("invalid deployment source revision")
    return str(biller), str(invoice)


def usable_token(value):
    return isinstance(value, str) and 0 < len(value) <= 4096 and value.isprintable() and value.strip() == value


def read_category(stderr):
    rules = (
        ("permission denied", (b"AuthorizationPermissionMismatch", b"AuthorizationFailed",
                               b"do not have the required permissions")),
        ("network access denied", (b"AuthorizationFailure", b"blocked by network rules")),
        ("authentication failed", (b"AuthenticationFailed", b"Authentication failure")),
        ("designated fixture not found", (b"ResourceNotFound", b"EntityNotFound", b"TableNotFound",
                                           b"The specified entity does not exist")),
    )
    for label, patterns in rules:
        if any(pattern in stderr for pattern in patterns):
            return label
    return "fixture lookup unavailable"


def lookup(biller, invoice, env):
    try:
        subscription=UUID(env["READONLY_AZURE_SUBSCRIPTION_ID"])
        tenant=UUID(env["READONLY_AZURE_TENANT_ID"])
        if not subscription.int or not tenant.int:
            raise ValueError()
    except (KeyError,TypeError,ValueError):
        raise FixtureUnavailable("invalid production Azure target") from None
    row_key = invoice.zfill(12)
    # Never allow a legacy account-key/connection-string environment variable
    # to select a different account or credential instead of the OIDC login.
    azure_env = {name: value for name, value in env.items()
                 if not name.startswith("AZURE_STORAGE_") and name != "READONLY_INVOICE_TOKEN"}
    try:
        account=subprocess.run(["az","account","show","--query","{id:id,tenant:tenantId}","--only-show-errors","--output","json"],
                               env=azure_env,capture_output=True,timeout=30)
        if account.returncode:
            raise FixtureUnavailable(read_category(account.stderr))
        current=json.loads(account.stdout)
        if UUID(current["id"])!=subscription or UUID(current["tenant"])!=tenant:
            raise FixtureUnavailable("wrong production Azure login")
    except (OSError,subprocess.TimeoutExpired):
        raise FixtureUnavailable("fixture lookup unavailable") from None
    except (KeyError,TypeError,ValueError,AttributeError):
        raise FixtureUnavailable("invalid Azure login response") from None
    command = ["az", "storage", "entity", "show", "--auth-mode", "login", "--subscription", str(subscription),
               "--account-name", ACCOUNT, "--table-name", "Invoice",
               "--partition-key", biller, "--row-key", row_key,
               "--select", "PartitionKey", "RowKey", "Token", "--only-show-errors",
               "--query", "{partition:PartitionKey,row:RowKey,token:Token}", "--output", "json"]
    try:
        result = subprocess.run(command, env=azure_env, capture_output=True, timeout=45)
    except (OSError, subprocess.TimeoutExpired):
        raise FixtureUnavailable("fixture lookup unavailable") from None
    if result.returncode:
        raise FixtureUnavailable(read_category(result.stderr))
    try:
        row = json.loads(result.stdout)
        if not isinstance(row, dict) or row.get("partition") != biller or row.get("row") != row_key:
            raise FixtureUnavailable("designated fixture key mismatch")
        token = row.get("token")
    except (TypeError, ValueError):
        raise FixtureUnavailable("invalid fixture response") from None
    if not usable_token(token):
        raise FixtureUnavailable("no saved fixture token")
    return token


def resolve(env):
    biller, invoice = coordinates(env)
    fallback = env.get("READONLY_INVOICE_TOKEN", "")
    try:
        token, source, state = lookup(biller, invoice, env), "existing_table_credential", "verified"
    except FixtureUnavailable as error:
        state = str(error)
        # An explicitly configured earlier credential is a safe compatibility
        # path only when lookup is unavailable or this row has no stored token.
        # The unchanged positive/negative HTTP checks then prove the exact pair.
        if not usable_token(fallback) or state not in {
            "permission denied", "network access denied", "authentication failed",
            "fixture lookup unavailable", "no saved fixture token",
        }:
            raise
        token, source = fallback, "existing_configured_credential"
    child = {name: value for name, value in env.items() if not name.startswith("AZURE_STORAGE_")}
    child.update(READONLY_INVOICE_BILLER_ID=biller, READONLY_INVOICE_ID=invoice, READONLY_INVOICE_TOKEN=token)
    return child, source, state


def run(env, report):
    result = {"commit": env.get("READONLY_EXPECTED_COMMIT", ""), "checks": [], "success": False}
    try:
        child_env, source, state = resolve(env)
    except FixtureUnavailable as error:
        result["credential_lookup"] = str(error)
        report.parent.mkdir(parents=True, exist_ok=True)
        report.write_text(json.dumps(result, indent=2) + "\n")
        print("UNVERIFIED existing invoice fixture (" + str(error) + ")")
        return 1

    print("Fixture credential source: " + source + "; lookup: " + state)
    # The raw token is only passed to the existing HTTP verifier in its process
    # environment; never stored in a step output, file, argv or artifact.
    command = [sys.executable, str(Path(__file__).with_name("read-only-deployment.py")),
               "--require-fixture", "--report", str(report)]
    try:
        status = subprocess.run(command, env=child_env, check=False).returncode
    except OSError:
        status = 1
    try:
        result = json.loads(report.read_text())
    except (OSError, ValueError):
        result["success"] = False
    expected = {"deployed_commit", "missing_invoice", "missing_link_token",
                "existing_test_invoice_html", "existing_test_invoice_wrong_token"}
    checks = result.get("checks", [])
    result["success"] = (status == 0 and result.get("success") is True and len(checks) == 5
                         and {item.get("check") for item in checks if item.get("passed") is True} == expected)
    result["credential_source"] = source
    result["credential_lookup"] = state
    report.parent.mkdir(parents=True, exist_ok=True)
    report.write_text(json.dumps(result, indent=2) + "\n")
    return 0 if result["success"] else 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report", required=True, type=Path)
    args = parser.parse_args()
    raise SystemExit(run(os.environ, args.report))
